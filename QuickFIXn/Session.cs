using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Store;
using QuickFix.Util;

namespace QuickFix;

// TODO for v2.0: reduce public interface

/// <summary>
/// The Session is the primary FIX abstraction for message communication.
/// It performs sequencing and error recovery and represents a communication
/// channel to a counterparty. Sessions are independent of specific communication
/// layer connections. A Session is defined as starting with message sequence number
/// of 1 and ending when the session is reset. The Session could span many sequential
/// connections (it cannot operate on multiple connections simultaneously).
/// </summary>
public class Session : IDisposable
{
    private static readonly Dictionary<SessionID, Session> Sessions = new();

    private readonly Lock _sync = new();
    private IResponder? _responder;
    private volatile bool _batchFaulted;
    private bool _preparingBatch;
    private readonly SessionSchedule _schedule;
    private readonly SessionState _state;
    private readonly IMessageFactory _msgFactory;
    private readonly bool _appDoesEarlyIntercept;

    private const LogLevel MessagesLogLevel = LogLevel.Information;

    #region Properties

    // state
    public IMessageStore MessageStore => _state.MessageStore;
    public ILogger Log => _state.Log;
    public bool IsInitiator => _state.IsInitiator;
    public bool IsAcceptor => !_state.IsInitiator;
    public bool IsEnabled => _state.IsEnabled;
    public bool IsSessionTime => _schedule.IsSessionTime(DateTime.UtcNow);
    public bool IsLoggedOn => ReceivedLogon && SentLogon;
    public bool SentLogon => _state.SentLogon;
    public bool ReceivedLogon => _state.ReceivedLogon;

    public bool IsNewSession
    {
        get
        {
            DateTime? creationTime = _state.CreationTime;
            return creationTime.HasValue == false
                || _schedule.IsNewSession(creationTime.Value, DateTime.UtcNow);
        }
    }

    /// <summary>
    /// Session setting for heartbeat interval (in seconds)
    /// </summary>
    public int HeartBtInt => _state.HeartBtInt;

    /// <summary>
    /// Session setting for enabling message latency checks
    /// </summary>
    public bool CheckLatency { get; set; }

    /// <summary>
    /// Session setting for maximum message latency (in seconds)
    /// </summary>
    public int MaxLatency { get; set; }

    /// <summary>
    /// Send a logout if counterparty times out and does not heartbeat
    /// in response to a TestRequeset. Defaults to false
    /// </summary>
    public bool SendLogoutBeforeTimeoutDisconnect { get; set; }

    /// <summary>
    /// Gets or sets the next expected outgoing sequence number
    /// </summary>
    public SeqNumType NextSenderMsgSeqNum
    {
        get => _state.NextSenderMsgSeqNum;
        set => _state.NextSenderMsgSeqNum = value;
    }

    /// <summary>
    /// Gets or sets the next expected incoming sequence number
    /// </summary>
    public SeqNumType NextTargetMsgSeqNum
    {
        get => _state.NextTargetMsgSeqNum;
        set => _state.NextTargetMsgSeqNum = value;
    }

    /// <summary>
    /// Logon timeout in seconds
    /// </summary>
    public int LogonTimeout
    {
        get => _state.LogonTimeout;
        set => _state.LogonTimeout = value;
    }

    /// <summary>
    /// Logout timeout in seconds
    /// </summary>
    public int LogoutTimeout
    {
        get => _state.LogoutTimeout;
        set => _state.LogoutTimeout = value;
    }

    // unsynchronized properties
    /// <summary>
    /// Whether to persist messages or not. Setting to false forces quickfix
    /// to always send GapFills instead of resending messages.
    /// </summary>
    public bool PersistMessages { get; set; }

    /// <summary>
    /// Determines if session state should be restored from persistance
    /// layer when logging on. Useful for creating hot failover sessions.
    /// </summary>
    public bool RefreshOnLogon { get; set; }

    /// <summary>
    /// Reset sequence numbers on logon request
    /// </summary>
    public bool ResetOnLogon { get; set; }

    /// <summary>
    /// Reset sequence numbers to 1 after a normal logout
    /// </summary>
    public bool ResetOnLogout { get; set; }

    /// <summary>
    /// Reset sequence numbers to 1 after abnormal termination
    /// </summary>
    public bool ResetOnDisconnect { get; set; }

    /// <summary>
    /// Whether to send redundant resend requests
    /// </summary>
    public bool SendRedundantResendRequests { get; set; }

    /// <summary>
    /// Whether to resend session level rejects (msg type '3') when servicing a resend request
    /// </summary>
    public bool ResendSessionLevelRejects { get; set; }

    /// <summary>
    /// Whether to validate length and checksum of messages
    /// </summary>
    public bool ValidateLengthAndChecksum { get; set; }

    /// <summary>
    /// Whether to validates Comp IDs for each message
    /// </summary>
    public bool CheckCompID { get; set; }

    /// <summary>
    /// Gets or sets the time stamp precision.
    /// </summary>
    /// <value>
    /// The time stamp precision.
    /// </value>
    public TimePrecision TimeStampPrecision
    {
        get;
        set;
    }

    /// <summary>
    /// Adds the last message sequence number processed in the header (tag 369)
    /// </summary>
    public bool EnableLastMsgSeqNumProcessed { get; set; }

    /// <summary>
    /// Ignores resend requests marked poss dup
    /// </summary>
    public bool IgnorePossDupResendRequests { get; set; }

    /// <summary>
    /// Sets a maximum number of messages to request in a resend request.
    /// </summary>
    public SeqNumType MaxMessagesInResendRequest { get; set; }

    /// <summary>
    /// This is the FIX field value, e.g. "6" for FIX44
    /// </summary>
    public ApplVerID? TargetDefaultApplVerId { get; set; }

    /// <summary>
    /// This is the FIX field value, e.g. "6" for FIX44
    /// </summary>
    public string SenderDefaultApplVerID { get; set; }

    public SessionID SessionID { get; set; }
    public IApplication Application { get; }
    public DataDictionaryProvider DataDictionaryProvider { get; }
    public DataDictionary.DataDictionary SessionDataDictionary { get; }
    public DataDictionary.DataDictionary ApplicationDataDictionary { get; }

    /// <summary>
    /// Returns whether the Session has a Responder. This method is synchronized
    /// </summary>
    public bool HasResponder { get { Thread.MemoryBarrier(); return _responder is not null; } }

    /// <summary>
    /// Returns whether the Sessions will allow ResetSequence messages sent as
    /// part of a resend request (PossDup=Y) to omit the OrigSendingTime
    /// </summary>
    public bool RequiresOrigSendingTime { get; set; }

    /// <summary>
    /// True if session is waiting for ResendRequest content.
    /// If the RR's EndSeqNo is 0 aka infinite, then this becomes
    /// false after the first resent message is received.
    /// Else it remains true until EndSeqNo is received.
    /// </summary>
    internal bool IsResendRequested => _state.IsResendRequested();

    public bool CmeEnhancedResend { get; set; }

    public int[] RedactFieldsInLogs { get; set; } = [];
    public string RedactionLogText { get; set; } = "<redacted>";

    public char FieldSeparatorInMessageLogs { get; set; } = Message.SOH;

    #endregion

    internal Session(
        bool isInitiator,
        IApplication app,
        IMessageStoreFactory storeFactory,
        SessionID sessId,
        DataDictionaryProvider dataDictProvider,
        SessionSchedule sessionSchedule,
        int heartBtInt,
        IQuickFixLoggerFactory loggerFactory,
        IMessageFactory msgFactory,
        string senderDefaultApplVerId)
    {
        _schedule = sessionSchedule;
        _msgFactory = msgFactory;
        _appDoesEarlyIntercept = app is IApplicationExt;

        Application = app;
        SessionID = sessId;
        DataDictionaryProvider = new DataDictionaryProvider(dataDictProvider);
        SenderDefaultApplVerID = senderDefaultApplVerId;

        SessionDataDictionary = DataDictionaryProvider.GetSessionDataDictionary(SessionID.BeginString);
        ApplicationDataDictionary = SessionID.IsFIXT
            ? DataDictionaryProvider.GetApplicationDataDictionary(SenderDefaultApplVerID)
            : SessionDataDictionary;

        ILogger logger = loggerFactory.CreateSessionLogger(sessId);

        _state = new SessionState(isInitiator, logger, heartBtInt, storeFactory.Create(sessId));

        // Configuration defaults.
        // Will be overridden by the SessionFactory with values in the user's configuration.
        PersistMessages = true;
        ResetOnDisconnect = false;
        SendRedundantResendRequests = false;
        ResendSessionLevelRejects = false;
        ValidateLengthAndChecksum = true;
        CheckCompID = true;
        TimeStampPrecision = TimePrecision.Millisecond;
        EnableLastMsgSeqNumProcessed = false;
        MaxMessagesInResendRequest = 0;
        SendLogoutBeforeTimeoutDisconnect = false;
        IgnorePossDupResendRequests = false;
        RequiresOrigSendingTime = true;
        CheckLatency = true;
        MaxLatency = 120;

        if (!IsSessionTime)
            Reset("Out of SessionTime (Session construction)");
        else if (IsNewSession)
            Reset("New session");

        lock (Sessions)
        {
            Sessions[SessionID] = this;
        }

        Application.OnCreate(SessionID);
        Log.Log(LogLevel.Information, "Created session");
    }

    #region Static Methods

    /// <summary>
    /// Looks up a Session by its SessionID
    /// </summary>
    /// <param name="sessionId">the SessionID of the Session</param>
    /// <returns>the Session if found, else returns null</returns>
    public static Session? LookupSession(SessionID sessionId)
    {
        lock (Sessions) {
            if (Sessions.TryGetValue(sessionId, out Session? result))
                return result;
        }

        return null;
    }

    /// <summary>
    /// Looks up a Session by its SessionID
    /// </summary>
    /// <param name="sessionId">the SessionID of the Session</param>
    /// <returns>the true if Session exists, false otherwise</returns>
    public static bool DoesSessionExist(SessionID sessionId)
    {
        return LookupSession(sessionId) is not null;
    }

    /// <summary>
    /// Sends a message to the session specified by the provider session ID.
    /// </summary>
    /// <param name="message">FIX message</param>
    /// <param name="sessionId">target SessionID</param>
    /// <returns>true if send was successful, false otherwise</returns>
    public static bool SendToTarget(Message message, SessionID sessionId)
    {
        message.SetSessionID(sessionId);
        Session? session = Session.LookupSession(sessionId);
        if (session is null)
            throw new SessionNotFound(sessionId);
        return session.Send(message);
    }

    /// <summary>
    /// Send to session indicated by header fields in message
    /// </summary>
    /// <param name="message"></param>
    /// <returns></returns>
    public static bool SendToTarget(Message message)
    {
        return SendToTarget(message, message.GetSessionID(message));
    }

    #endregion

    /// <summary>
    /// Persists an ordered batch of application messages before submitting any of them to the transport.
    /// </summary>
    /// <param name="messages">Between one and 64 application messages, in send order.</param>
    /// <returns>One result per input. True means transport submission, not counterparty receipt.
    /// False means the session was unavailable or ToApp rejected that message with DoNotSend.</returns>
    /// <remarks>
    /// Requires PersistMessages, an IBatchMessageStore, and ResetOnDisconnect/ResetOnLogout disabled.
    /// Callbacks must not send recursively, reset the session, or change assigned sequence numbers.
    /// An exception during preparation, persistence, or submission disables and disconnects this
    /// session instance and prevents further sends. Some messages may already have reached the
    /// counterparty. Reconcile stored history and sequence numbers before creating a replacement
    /// session; never retry the batch blindly. Existing single-message sends are unchanged until
    /// a batch fails. Do not modify the input collection or its messages during the call.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The collection is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The batch size is outside the supported range.</exception>
    /// <exception cref="ArgumentException">An entry is null or an administrative message.</exception>
    /// <exception cref="InvalidOperationException">The store or settings do not support batching,
    /// a callback violates the batch contract, submission fails, or the session has been fenced.</exception>
    public bool[] SendApplicationBatch(IReadOnlyList<Message> messages)
        => SendApplicationBatch(messages, out _);

    /// <summary>
    /// Sends an application batch and reports monotonic timestamps for a successful submission.
    /// </summary>
    /// <param name="messages">Between one and 64 application messages, in send order.</param>
    /// <param name="timings">Stopwatch timestamps, or default if no messages were submitted.</param>
    /// <returns>Per-message submission results; see the single-parameter overload.</returns>
    /// <remarks>Has the same preconditions and failure semantics as
    /// <see cref="SendApplicationBatch(IReadOnlyList{Message})"/>.</remarks>
    public bool[] SendApplicationBatch(IReadOnlyList<Message> messages, out ApplicationBatchTimings timings)
    {
        ArgumentNullException.ThrowIfNull(messages);
        timings = default;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        if (messages.Count is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(messages));
        lock (_sync)
        {
            var lockAcquired = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_batchFaulted) throw new InvalidOperationException("Batch session is fenced; reconcile its store before recreating it");
            if (_preparingBatch) throw new InvalidOperationException("Reentrant batch send");
            if (!PersistMessages || MessageStore is not IBatchMessageStore store)
                throw new InvalidOperationException("Batch send requires a persistent batch-capable store");
            if (ResetOnDisconnect || ResetOnLogout)
                throw new InvalidOperationException("Batch sends require history to survive disconnect and logout");
            foreach (var message in messages)
            {
                if (message is null)
                    throw new ArgumentException("Batch entries must not be null", nameof(messages));
                if (Message.IsAdminMsgType(message.Header.GetString(Tags.MsgType)))
                    throw new ArgumentException("Administrative messages use normal Send", nameof(messages));
            }
            if (!IsLoggedOn || !IsEnabled || !IsSessionTime)
                return new bool[messages.Count];

            var results = new bool[messages.Count];
            var prepared = new List<string>(messages.Count);
            var indices = new List<int>(messages.Count);
            var firstSequence = _state.NextSenderMsgSeqNum;
            try
            {
                _preparingBatch = true;
                for (var index = 0; index < messages.Count; index++)
                {
                    var message = messages[index];
                    message.Header.RemoveField(Tags.PossDupFlag);
                    message.Header.RemoveField(Tags.OrigSendingTime);
                    var sequence = checked(firstSequence + (SeqNumType)prepared.Count);
                    InitializeHeader(message, sequence);
                    try
                    {
                        Application.ToApp(message, SessionID);
                    }
                    catch (DoNotSend)
                    {
                        continue;
                    }
                    if (message.Header.GetULong(Tags.MsgSeqNum) != sequence)
                        throw new InvalidOperationException("Application callback changed the assigned FIX sequence");
                    if (Message.IsAdminMsgType(message.Header.GetString(Tags.MsgType)))
                        throw new InvalidOperationException("Application callback changed the message to an administrative type");
                    prepared.Add(message.ConstructString());
                    indices.Add(index);
                }
                _preparingBatch = false;
                if (prepared.Count == 0) return results;
                if (!IsLoggedOn || !IsEnabled || !IsSessionTime || _state.NextSenderMsgSeqNum != firstSequence)
                    throw new InvalidOperationException("Session state changed during batch preparation");
                // Reserve the next sequence as well as the numbers assigned to this batch.
                _ = checked(firstSequence + (SeqNumType)prepared.Count);
                var preparedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                store.StoreOutgoingBatch(firstSequence, prepared);
                var persisted = System.Diagnostics.Stopwatch.GetTimestamp();
                for (var index = 0; index < prepared.Count; index++)
                {
                    if (!Send(prepared[index]))
                        throw new InvalidOperationException("Transport failed after batch persistence; send outcome needs reconciliation");
                    results[indices[index]] = true;
                }
                timings = new(started, lockAcquired, preparedAt, persisted, System.Diagnostics.Stopwatch.GetTimestamp());
                return results;
            }
            catch
            {
                _preparingBatch = false;
                _batchFaulted = true;
                Logout("FIX batch failed; reconciliation required");
                Disconnect("FIX batch failed; reconciliation required");
                throw;
            }
        }
    }

    /// <summary>
    /// Sends a message via the session indicated by the header fields
    /// </summary>
    /// <param name="message">message to send</param>
    /// <returns>true if was sent successfully</returns>
    public virtual bool Send(Message message)
    {
        message.Header.RemoveField(Fields.Tags.PossDupFlag);
        message.Header.RemoveField(Fields.Tags.OrigSendingTime);
        return SendRaw(message);
    }

    /// <summary>
    /// Sends a message
    /// </summary>
    /// <param name="message"></param>
    /// <returns></returns>
    public bool Send(string message)
    {
        lock (_sync)
        {
            if (_batchFaulted)
                return false;
            if (_preparingBatch)
                throw new InvalidOperationException("Reentrant send during batch preparation");

            if (_responder is null)
                return false;

            if (Log.IsEnabled(MessagesLogLevel))
            {
                using (Log.BeginScope(new Dictionary<string, object>
                       {
                           { "MessageType", Message.GetMsgType(message) }
                       }))
                {
                    Log.Log(MessagesLogLevel, LogEventIds.OutgoingMessage, "{Message}",
                        LogAssist.PrepareFixMessageForLog(message, this));
                }
            }

            return _responder.Send(message);
        }
    }

    /// <summary>
    /// Sets some internal state variables to enable the session.
    /// </summary>
    public void Logon()
    {
        if (_batchFaulted)
            return;

        _state.IsEnabled = true;
        _state.LogoutReason = "";
    }

    /// <summary>
    /// Sets some internal state variables to disable the session.
    /// Users will be disconnected on next cycle.
    /// (This function is for actively initiating a logout,
    /// it is NOT for processing a logout request from the counterparty.)
    /// </summary>
    public void Logout(string reason = "")
    {
        _state.IsEnabled = false;
        _state.LogoutReason = reason;
    }

    /// <summary>
    /// Logs out from session and closes the network connection
    /// </summary>
    /// <param name="reason"></param>
    public void Disconnect(string reason)
    {
        lock (_sync)
        {
            if (_responder is not null)
            {
                Log.Log(LogLevel.Information, "Session {SessionID} disconnecting: {Reason}", SessionID, reason);
                _responder.Disconnect();
                _responder = null;
            }
            else
            {
                Log.Log(LogLevel.Information, "Session {SessionID} already disconnected: {Reason}",
                    SessionID, reason);
            }

            if (_state.ReceivedLogon || _state.SentLogon)
            {
                _state.ReceivedLogon = false;
                _state.SentLogon = false;
                Application.OnLogout(SessionID);
            }

            _state.SentLogout = false;
            _state.ReceivedReset = false;
            _state.SentReset = false;
            _state.ClearQueue();
            _state.LogoutReason = "";
            if (ResetOnDisconnect && !_batchFaulted)
                _state.Reset("ResetOnDisconnect");
            _state.ResetResendRange();
        }
    }

    /// <summary>
    /// There's no message to process, but check the session state to see if there's anything to do
    /// (e.g. send heartbeat, logout at end of session, etc)
    /// </summary>
    public void Next()
    {
        if (_batchFaulted)
            return;

        if (!HasResponder)
            return;

        if (!IsSessionTime)
        {
            if(IsInitiator)
                Reset("Out of SessionTime (Session.Next())");
            else
                Reset("Out of SessionTime (Session.Next())", "Message received outside of session time");
            return;
        }

        if (IsNewSession && !TryResetState("New session (detected in Next())"))
            return;

        if (!IsEnabled)
        {
            if (!IsLoggedOn)
                return;

            if (!_state.SentLogout)
            {
                Log.Log(LogLevel.Information, "Initiated logout request");
                GenerateLogout(_state.LogoutReason);
            }
        }

        if (!_state.ReceivedLogon)
        {
            if (_state.ShouldSendLogon && IsTimeToGenerateLogon())
            {
                if (GenerateLogon())
                    Log.Log(LogLevel.Information, "Initiated logon request");
                else
                    Log.Log(LogLevel.Error, "Error during logon request initiation");

            }
            else if (_state.SentLogon && _state.LogonTimedOut())
            {
                Disconnect("Timed out waiting for logon response");
            }
            return;
        }

        if (0 == _state.HeartBtInt)
            return;

        if (_state.LogoutTimedOut())
            Disconnect("Timed out waiting for logout response");

        if (_state.WithinHeartbeat())
            return;

        if (_state.TimedOut())
        {
            if (SendLogoutBeforeTimeoutDisconnect)
                GenerateLogout();
            Disconnect("Timed out waiting for heartbeat");
        }
        else
        {
            if (_state.NeedTestRequest())
            {
                GenerateTestRequest("TEST");
                _state.TestRequestCounter += 1;
                Log.Log(LogLevel.Information, "Sent test request TEST");
            }
            else if (_state.NeedHeartbeat())
            {
                GenerateHeartbeat();
            }
        }
    }

    /// <summary>
    /// Process a message (in string form) from the counterparty
    /// </summary>
    /// <param name="msgStr"></param>
    public void Next(string msgStr)
    {
        if (_batchFaulted)
            return;

        NextMessage(msgStr);
        _state.LastProcessedMessageWasQueued = false;
        NextQueued();
    }

    /// <summary>
    /// Process a message (in string form) from the counterparty
    /// </summary>
    /// <param name="msgStr"></param>
    private void NextMessage(string msgStr)
    {
        try
        {
            if (Log.IsEnabled(MessagesLogLevel))
            {
                using (Log.BeginScope(new Dictionary<string, object>
                       {
                           { "MessageType", Message.GetMsgType(msgStr) }
                       }))
                {
                    Log.Log(MessagesLogLevel, LogEventIds.IncomingMessage, "{Message}",
                        LogAssist.PrepareFixMessageForLog(msgStr, this));
                }
            }
        } catch (Exception)
        {
            Log.Log(MessagesLogLevel, LogEventIds.IncomingMessage, "{Message}",
                LogAssist.PrepareFixMessageForLog(msgStr, this));
        }

        MessageBuilder msgBuilder = new MessageBuilder(
                msgStr,
                SenderDefaultApplVerID,
                ValidateLengthAndChecksum,
                SessionDataDictionary,
                ApplicationDataDictionary,
                _msgFactory);

        Next(msgBuilder);
    }

    /// <summary>
    /// Process a message from the counterparty.
    /// </summary>
    /// <param name="msgBuilder"></param>
    internal void Next(MessageBuilder msgBuilder)
    {
        if (_batchFaulted)
            return;

        if (!IsSessionTime)
        {
            Reset("Out of SessionTime (Session.Next(message))", "Message received outside of session time");
            return;
        }

        if (IsNewSession && !TryResetState("New session (detected in Next(Message))"))
            return;

        Message? message = null; // declared outside of try-block so that catch-blocks can use it

        try
        {
            message = msgBuilder.Build();

            if (_appDoesEarlyIntercept)
                ((IApplicationExt)Application).FromEarlyIntercept(message, SessionID);

            string msgType = msgBuilder.MsgType.Value;
            string beginString = msgBuilder.BeginString;

            if (!beginString.Equals(SessionID.BeginString))
                throw new UnsupportedVersion(beginString);


            if (MsgType.LOGON.Equals(msgType)) {
                TargetDefaultApplVerId = SessionID.IsFIXT
                    ? new ApplVerID(message.GetString(Fields.Tags.DefaultApplVerID))
                    : Message.GetApplVerID(beginString);
            }

            if (SessionID.IsFIXT && !Message.IsAdminMsgType(msgType))
            {
                DataDictionary.DataDictionary.Validate(message, SessionDataDictionary, ApplicationDataDictionary, beginString, msgType);
            }
            else
            {
                DataDictionary.DataDictionary.Validate(message, SessionDataDictionary, SessionDataDictionary, beginString, msgType);
            }

            if (MsgType.LOGON.Equals(msgType))
                NextLogon(message);
            else if (MsgType.LOGOUT.Equals(msgType))
                NextLogout(message);
            else if (!IsLoggedOn)
                Disconnect($"Received msg type '{msgType}' when not logged on");
            else if (MsgType.HEARTBEAT.Equals(msgType))
                NextHeartbeat(message);
            else if (MsgType.TEST_REQUEST.Equals(msgType))
                NextTestRequest(message);
            else if (MsgType.SEQUENCE_RESET.Equals(msgType))
                NextSequenceReset(message);
            else if (MsgType.RESEND_REQUEST.Equals(msgType))
                NextResendRequest(message);
            else
            {
                if (!Verify(message))
                    return;
                _state.IncrNextTargetMsgSeqNum();
            }

        }
        catch (InvalidMessage e)
        {
            Log.Log(LogLevel.Information, "{Message}", e.Message);

            try
            {
                if (MsgType.LOGON.Equals(msgBuilder.MsgType.Value))
                    Disconnect("Logon message is not valid");
            }
            catch (MessageParseError)
            { }

            throw;
        }
        catch (TagException e)
        {
            if (e.InnerException is not null)
                Log.Log(LogLevel.Error, "{Message}", e.InnerException.Message);
            GenerateReject(msgBuilder, e.sessionRejectReason, e.Field);
        }
        catch (UnsupportedVersion uvx)
        {
            if (MsgType.LOGOUT.Equals(msgBuilder.MsgType.Value))
            {
                NextLogout(message!);
            }
            else
            {
                Log.Log(LogLevel.Error, uvx, "{Message}", uvx.ToString());
                GenerateLogout(uvx.Message);
                _state.IncrNextTargetMsgSeqNum();
            }
        }
        catch (MessageFactoryNotFound mfnf)
        {
            if (MsgType.LOGOUT.Equals(msgBuilder.MsgType.Value))
            {
                NextLogout(message!);
            }
            else
            {
                // We shouldn't send that question to the counterparty, but local devs should see it
                Log.Log(LogLevel.Error, mfnf,
                    "{Message} (Did you forget a message package dependency?)", mfnf.ToString());
                GenerateLogout(mfnf.Message);
                _state.IncrNextTargetMsgSeqNum();
            }
        }
        catch (UnsupportedMessageType e)
        {
            Log.Log(LogLevel.Error, e, "Unsupported message type: {Message}", e.Message);
            GenerateBusinessMessageReject(message!, Fields.BusinessRejectReason.UNKNOWN_MESSAGE_TYPE, 0);
        }
        catch (FieldNotFoundException e)
        {
            Log.Log(LogLevel.Warning, e, "Rejecting invalid message, field not found: {Message}", e.Message);
            if (string.CompareOrdinal(SessionID.BeginString, FixValues.BeginString.FIX42) >= 0 && message!.IsApp())
            {
                GenerateBusinessMessageReject(message, Fields.BusinessRejectReason.CONDITIONALLY_REQUIRED_FIELD_MISSING, e.Field);
            }
            else
            {
                if (MsgType.LOGON.Equals(msgBuilder.MsgType.Value))
                {
                    Log.Log(LogLevel.Error, "Required field missing from logon");
                    Disconnect("Required field missing from logon");
                }
                else
                    GenerateReject(msgBuilder, new QuickFix.FixValues.SessionRejectReason(SessionRejectReason.REQUIRED_TAG_MISSING, "Required Tag Missing"), e.Field);
            }
        }
        catch (RejectLogon e)
        {
            GenerateLogout(e.Message);
            Disconnect(e.ToString());
        }

        Next();
    }

    protected void NextLogon(Message logon)
    {
        bool shouldReset = false;
        string resetReason = "";

        _state.ReceivedReset = logon.IsSetField(ResetSeqNumFlag.TAG) && logon.GetBoolean(ResetSeqNumFlag.TAG);

        if (_state.ReceivedReset)
        {
            Log.Log(LogLevel.Information, "Sequence numbers reset due to ResetSeqNumFlag=Y");
            if (!_state.SentReset)
            {
                shouldReset = true;
                resetReason = "Reset requested by counterparty";
            }
        }

        if (!shouldReset && IsAcceptor && ResetOnLogon)
        {
            shouldReset = true;
            resetReason = "ResetOnLogon";
        }

        if (!Verify(logon, false, !shouldReset))
            return;

        // Don't reset until Verify has passed (i.e. ensure any custom FromAdmin validations run first)
        if (shouldReset && !TryResetState(resetReason))
            return;

        if (RefreshOnLogon)
            Refresh();

        if (!IsGoodTime(logon))
        {
            Log.Log(LogLevel.Error, "Logon has bad sending time");
            Disconnect("bad sending time");
            return;
        }

        _state.ReceivedLogon = true;
        Log.Log(LogLevel.Information, "Received logon");
        if (IsAcceptor)
        {
            int heartBtInt = logon.GetInt(Fields.Tags.HeartBtInt);
            _state.HeartBtInt = heartBtInt;
            GenerateLogon(logon);
            Log.Log(LogLevel.Information, "Responding to logon request; heartbeat is {HeartBtInt} seconds",
                heartBtInt);
        }

        _state.SentReset = false;
        _state.ReceivedReset = false;

        SeqNumType msgSeqNum = logon.Header.GetULong(Fields.Tags.MsgSeqNum);
        if (IsTargetTooHigh(msgSeqNum) && !_state.ReceivedReset)
        {
            DoTargetTooHigh(logon, msgSeqNum);
        }
        else
        {
            _state.IncrNextTargetMsgSeqNum();
        }

        if (IsLoggedOn)
            Application.OnLogon(SessionID);
    }

    protected void NextTestRequest(Message testRequest)
    {
        if (!Verify(testRequest))
            return;
        GenerateHeartbeat(testRequest);
        _state.IncrNextTargetMsgSeqNum();
    }

    protected void NextResendRequest(Message resendReq)
    {
        if (!Verify(resendReq, false, false))
            return;
        try {
            SeqNumType msgSeqNum;
            if (!(IgnorePossDupResendRequests && resendReq.Header.IsSetField(Tags.PossDupFlag)))
            {
                SeqNumType begSeqNo = resendReq.GetULong(Fields.Tags.BeginSeqNo);
                SeqNumType endSeqNo = resendReq.GetULong(Fields.Tags.EndSeqNo);
                Log.Log(LogLevel.Information, "Got resend request from {BeginSeqNo} to {EndSeqNo}",
                    begSeqNo, endSeqNo);

                string beginString = resendReq.Header.GetString(Tags.BeginString);
                if (endSeqNo==0 || (endSeqNo == 999999 && !BeginStringIsFix42OrAbove(beginString)))
                    endSeqNo = _state.NextSenderMsgSeqNum - 1;

                if (!PersistMessages)
                {
                    endSeqNo++;
                    SeqNumType next = _state.NextSenderMsgSeqNum;
                    if (endSeqNo > next)
                        endSeqNo = next;
                    GenerateSequenceReset(resendReq, begSeqNo, endSeqNo);
                    msgSeqNum = resendReq.Header.GetULong(Tags.MsgSeqNum);
                    if (!IsTargetTooHigh(msgSeqNum) && !IsTargetTooLow(msgSeqNum))
                    {
                        _state.IncrNextTargetMsgSeqNum();
                    }
                    return;
                }

                List<string> messages = new List<string>();
                _state.Get(begSeqNo, endSeqNo, messages);
                SeqNumType current = begSeqNo;
                SeqNumType begin = 0;
                foreach (string msgStr in messages)
                {
                    Message msg = new Message();
                    msg.FromString(msgStr, true, SessionDataDictionary, ApplicationDataDictionary, _msgFactory, ignoreBody: false);
                    msgSeqNum = msg.Header.GetULong(Tags.MsgSeqNum);

                    if (current != msgSeqNum && begin == 0)
                    {
                        begin = current;
                    }

                    if (!IsResendable(msg))
                    {
                        if (begin == 0)
                        {
                            begin = msgSeqNum;
                        }
                    }
                    else
                    {

                        InitializeResendFields(msg);
                        if(!ResendApproved(msg, SessionID))
                        {
                            continue;
                        }

                        if (begin != 0)
                        {
                            GenerateSequenceReset(resendReq, begin, msgSeqNum);
                        }
                        Send(msg.ConstructString());
                        begin = 0;
                    }
                    current = msgSeqNum + 1;
                }

                SeqNumType nextSeqNum = _state.NextSenderMsgSeqNum;
                if (++endSeqNo > nextSeqNum)
                {
                    endSeqNo = nextSeqNum;
                }

                if (begin == 0)
                {
                    begin = current;
                }

                if (endSeqNo > begin)
                {
                    GenerateSequenceReset(resendReq, begin, endSeqNo);
                }
            }
            msgSeqNum = resendReq.Header.GetULong(Tags.MsgSeqNum);
            if (!IsTargetTooHigh(msgSeqNum) && !IsTargetTooLow(msgSeqNum))
            {
                _state.IncrNextTargetMsgSeqNum();
            }

        }
        catch (Exception e)
        {
            Log.Log(LogLevel.Error, e, "ERROR during resend request {Message}", e.Message);
        }
    }

    private bool ResendApproved(Message msg, SessionID sessionId)
    {
        try
        {
            Application.ToApp(msg, sessionId);
        }
        catch (DoNotSend)
        {
            return false;
        }

        return true;
    }

    protected void NextLogout(Message logout)
    {
        if (!Verify(logout, false, false))
            return;

        string disconnectReason;

        if (_state.SentLogout)
        {
            // We initiated the logout, and this is the response.
            disconnectReason = "Received logout response";
            Log.Log(LogLevel.Information, "{Message}", disconnectReason);

            _state.IncrNextTargetMsgSeqNum();
            if (ResetOnLogout && !TryResetState("ResetOnLogout"))
                return;
        }
        else
        {
            // Counterparty is initiating the logout
            disconnectReason = "Received logout request";
            Log.Log(LogLevel.Information, "{Message}", disconnectReason);
            GenerateLogout(logout);
            Log.Log(LogLevel.Information, "Sending logout response");


            _state.IncrNextTargetMsgSeqNum();
            if (ResetOnLogout)
            {
                if (!TryResetState("ResetOnLogout"))
                    return;
            }
            else if (CmeEnhancedResend && logout.IsSetField(789) && logout.GetInt(789) == 1) {
                // Reset, but preserve target seqnum
                SeqNumType n = _state.NextTargetMsgSeqNum;
                if (!TryResetState("Session reset because CME Logout has tag 789=1"))
                    return;
                NextTargetMsgSeqNum = n;
            }
        }

        Disconnect(disconnectReason);
    }

    protected void NextHeartbeat(Message heartbeat)
    {
        if (!Verify(heartbeat))
            return;
        _state.IncrNextTargetMsgSeqNum();
    }

    // using this variable is hacky, but I didn't come up with a better solution
    private bool _didHandleCmeEnhancedResendGapFill = false;

    protected void NextSequenceReset(Message sequenceReset)
    {
        _didHandleCmeEnhancedResendGapFill = false;

        bool isGapFill = false;
        if (sequenceReset.IsSetField(Tags.GapFillFlag))
            isGapFill = sequenceReset.GetBoolean(Tags.GapFillFlag);

        SeqNumType newSeqNo = sequenceReset.GetULong(Tags.NewSeqNo);
        Log.Log(LogLevel.Information, "Received SequenceRequest FROM: {NextTargetMsgSeqNum} TO: {NewSeqNo}",
            _state.NextTargetMsgSeqNum, newSeqNo);

        if (newSeqNo < _state.NextTargetMsgSeqNum)
        {
            GenerateReject(sequenceReset, FixValues.SessionRejectReason.VALUE_IS_INCORRECT);
            return;
        }

        // This may possibly set _didHandleCmeEnhancedResendGapFill=true if CmeEnhancedResend mode enabled
        if (!Verify(sequenceReset, isGapFill, isGapFill))
            return;

        if (_didHandleCmeEnhancedResendGapFill)
        {
            _didHandleCmeEnhancedResendGapFill = false;
            // Return now, and don't proceed to set NextTargetMsgSeqNum in the next block!
            return;
        }

        if (newSeqNo > _state.NextTargetMsgSeqNum)
        {
            _state.NextTargetMsgSeqNum = newSeqNo;
        }
    }

    private void HandleCmeEnhancedResendGapFill(Message seqReset)
    {
        ResendRange range = _state.GetResendRange();
        SeqNumType newSeqNo = seqReset.GetULong(Tags.NewSeqNo);

        if (range.ChunkEndSeqNo == ResendRange.NOT_SET || range.ChunkEndSeqNo == range.EndSeqNo)
        {
            // We're either in a non-chunk situation or we're in the final chunk.
            if (newSeqNo > range.ActualEndSeqNo)
            {
                Log.Log(LogLevel.Information,
                    "ResendRequest for messages FROM: {BeginSeqNo} TO: {EndSeqNo} has been satisfied (by a gap fill).",
                    range.BeginSeqNo, range.EndSeqNo);
                _state.ResetResendRange();
            }
        }
        else // we're in a non-final chunk
        {
            SeqNumType max = range.ChunkEndSeqNo + 1;
            if (newSeqNo > max)
            {
                Log.Log(LogLevel.Information,
                    "The SequenceReset's NewSeqNo ({NewSeqNo}) is higher than my request ({BeginSeqNo}-{ChunkEndSeqNo}).  Per CME's expected behavior, I'll use {max}.",
                    newSeqNo, range.BeginSeqNo, range.ChunkEndSeqNo, max);
                newSeqNo = max;
            }
            if (newSeqNo == max)
            {
                Log.Log(LogLevel.Information,
                    "Chunked ResendRequest for messages FROM: {BeginSeqNo} TO: {ChunkEndSeqNo} has been satisfied (by a gap fill).",
                    range.BeginSeqNo, range.ChunkEndSeqNo);
                SeqNumType newStart = max;
                SeqNumType newChunkEnd = Math.Min(range.EndSeqNo, newStart + MaxMessagesInResendRequest); // TODO we can +1 this

                Message resendRequest = CreateResendRequest(seqReset.Header.GetString(Tags.BeginString),
                    newStart, newChunkEnd);
                if (EnableLastMsgSeqNumProcessed)
                    resendRequest.Header.SetField(new LastMsgSeqNumProcessed(seqReset.Header.GetULong(Tags.MsgSeqNum)));

                if (SendRaw(resendRequest))
                    Log.Log(LogLevel.Information, "Sent ResendRequest FROM: {NewStart} TO: {NewChunkEnd}", newStart, newChunkEnd);
                else
                    Log.Log(LogLevel.Information, "Error sending ResendRequest ({NewStart}, {NewChunkEnd})", newStart, newChunkEnd);

                range.UpdateChunk(newStart, newChunkEnd);
            }
            else if (newSeqNo >= range.BeginSeqNo)
            {
                range.MarkAsStarted();
            }
        }

        if(newSeqNo > _state.NextTargetMsgSeqNum)
            _state.NextTargetMsgSeqNum = newSeqNo;

        _didHandleCmeEnhancedResendGapFill = true;
    }

    public bool Verify(Message msg, bool checkTooHigh = true, bool checkTooLow = true)
    {
        string msgType;

        try
        {
            msgType = msg.Header.GetString(Fields.Tags.MsgType);
            string senderCompId = msg.Header.GetString(Fields.Tags.SenderCompID);
            string targetCompId = msg.Header.GetString(Fields.Tags.TargetCompID);

            if (!IsCorrectCompId(senderCompId, targetCompId))
            {
                GenerateReject(msg, FixValues.SessionRejectReason.COMPID_PROBLEM);
                GenerateLogout();
                return false;
            }

            if (checkTooHigh || checkTooLow)
            {
                SeqNumType msgSeqNum = msg.Header.GetULong(Fields.Tags.MsgSeqNum);

                if (checkTooHigh && IsTargetTooHigh(msgSeqNum))
                {
                    DoTargetTooHigh(msg, msgSeqNum);
                    return false;
                }
                if (checkTooLow && IsTargetTooLow(msgSeqNum))
                {
                    if (_state.LastProcessedMessageWasQueued
                        && msg.Header.GetString(35) == MsgType.SEQUENCE_RESET
                        && msg.GetBoolean(Tags.GapFillFlag))
                    {
                        Log.Log(LogLevel.Warning,
                            "SequenceReset-GapFill 34={MsgSeqNum} is too low (expected {NextTargetMsgSeqNum}), but in this case I'm going to obey it anyway",
                            msgSeqNum, _state.NextTargetMsgSeqNum);
                        // This is an uncommon situation, see #309
                    }
                    else
                    {
                        DoTargetTooLow(msg, msgSeqNum);
                        return false;
                    }
                }

                if (IsResendRequested)
                {
                    ResendRange range = _state.GetResendRange();

                    if (CmeEnhancedResend && msgType == MsgType.SEQUENCE_RESET && msg.GetBoolean(Tags.GapFillFlag))
                    {
                        HandleCmeEnhancedResendGapFill(msg);
                    }
                    else if (msgSeqNum >= range.ActualEndSeqNo)
                    {
                        Log.Log(LogLevel.Information,
                            "ResendRequest for messages FROM: {BeginSeqNo} TO: {EndSeqNo} has been satisfied.",
                            range.BeginSeqNo, range.EndSeqNo);
                        _state.ResetResendRange();
                    }
                    else if (msgSeqNum >= range.ChunkEndSeqNo)
                    {
                        Log.Log(LogLevel.Information,
                            "Chunked ResendRequest for messages FROM: {BeginSeqNo} TO: {ChunkEndSeqNo} has been satisfied",
                            range.BeginSeqNo, range.ChunkEndSeqNo);
                        SeqNumType newStart = range.ChunkEndSeqNo + 1;
                        SeqNumType newChunkEndSeqNo = Math.Min(range.EndSeqNo, range.ChunkEndSeqNo + MaxMessagesInResendRequest); // TODO we can +1 this

                        Message resendRequest = CreateResendRequest(msg.Header.GetString(Tags.BeginString),
                            newStart, newChunkEndSeqNo);
                        if (EnableLastMsgSeqNumProcessed)
                            resendRequest.Header.SetField(new LastMsgSeqNumProcessed(msgSeqNum));

                        if (SendRaw(resendRequest))
                        {
                            Log.Log(LogLevel.Information,
                                "Sent ResendRequest FROM: {NewStart} TO: {NewChunkEndSeqNo}",
                                newStart, newChunkEndSeqNo);
                        }
                        else
                        {
                            Log.Log(LogLevel.Information,
                                "Error sending ResendRequest ({NewStart}, {NewChunkEndSeqNo})",
                                newStart, newChunkEndSeqNo);
                        }

                        range.UpdateChunk(newStart, newChunkEndSeqNo);
                    }
                    else if (msgSeqNum >= range.BeginSeqNo)
                    {
                        range.MarkAsStarted();
                    }
                }
            }

            if (!IsGoodTime(msg))
            {
                Log.Log(LogLevel.Error, "Sending time accuracy problem");
                GenerateReject(msg, FixValues.SessionRejectReason.SENDING_TIME_ACCURACY_PROBLEM);
                GenerateLogout();
                return false;
            }
        }
        catch (Exception e)
        {
            Log.Log(LogLevel.Error, e, "Verify failed: {Message}", e.Message);
            Disconnect("Verify failed: " + e.Message);
            return false;
        }

        _state.LastReceivedTimeDT = DateTime.UtcNow;
        _state.TestRequestCounter = 0;

        if (Message.IsAdminMsgType(msgType))
            Application.FromAdmin(msg, SessionID);
        else
            Application.FromApp(msg, SessionID);

        return true;
    }

    public void SetResponder(IResponder responder)
    {
        if (!IsSessionTime)
            Reset("Out of SessionTime (Session.SetResponder)");

        lock (_sync)
        {
            _responder = responder;
        }
    }

    public void Refresh()
    {
        _state.Refresh();
    }

    /// <summary>
    /// Send a logout, disconnect, and reset session state
    /// </summary>
    /// <param name="loggedReason">message to log</param>
    /// <param name="logoutMessage">value to put in the Logout message's Text field (ignored if null/empty string)</param>
    public void Reset(string loggedReason, string? logoutMessage = null)
    {
        if (_batchFaulted)
            throw new InvalidOperationException("Batch session is fenced; reconcile its store before recreating it");

        if(IsLoggedOn)
            GenerateLogout(logoutMessage);
        Disconnect("Resetting...");
        if (!TryResetState(loggedReason))
            throw new InvalidOperationException("Batch session is fenced; reconcile its store before recreating it");
    }

    private bool TryResetState(string reason)
    {
        // A reset may have entered before a batch failed and then waited in a callback.
        // Check the fence while holding the same lock as batch persistence and failure.
        lock (_sync)
        {
            if (_batchFaulted)
                return false;
            if (_preparingBatch)
                throw new InvalidOperationException("Reset during batch preparation");
            _state.Reset(reason);
            return true;
        }
    }

    private void InitializeResendFields(Message message)
    {
        FieldMap header = message.Header;
        DateTime sendingTime = header.GetDateTime(Fields.Tags.SendingTime);
        InsertOrigSendingTime(header, sendingTime);
        header.SetField(new Fields.PossDupFlag(true));
        InsertSendingTime(header);
    }

    protected bool ShouldSendReset()
    {
        return string.CompareOrdinal(SessionID.BeginString, FixValues.BeginString.FIX41) >= 0
            && (ResetOnLogon || ResetOnLogout || ResetOnDisconnect)
            && _state.NextSenderMsgSeqNum == 1
            && _state.NextTargetMsgSeqNum == 1;
    }

    protected bool IsCorrectCompId(string senderCompId, string targetCompId)
    {
        if (!CheckCompID)
            return true;
        return SessionID.SenderCompID.Equals(targetCompId)
            && SessionID.TargetCompID.Equals(senderCompId);
    }

    /// TODO - this fn always returns true-- should it ever be false?
    protected bool IsTimeToGenerateLogon()
    {
        return true;
    }

    protected bool IsTargetTooHigh(SeqNumType msgSeqNum)
    {
        return msgSeqNum > _state.NextTargetMsgSeqNum;
    }

    protected bool IsTargetTooLow(SeqNumType msgSeqNum)
    {
        return msgSeqNum < _state.NextTargetMsgSeqNum;
    }

    protected void DoTargetTooHigh(Message msg, SeqNumType msgSeqNum)
    {
        string beginString = msg.Header.GetString(Fields.Tags.BeginString);

        Log.Log(LogLevel.Warning, "MsgSeqNum too high, expecting {NextSeqNum} but received {MsgSeqNum}", _state.NextTargetMsgSeqNum, msgSeqNum);
        _state.Queue(msgSeqNum, msg);

        if (IsResendRequested)
        {
            ResendRange range = _state.GetResendRange();

            if (CmeEnhancedResend && !range.IsResendStarted)
            {
                return; // don't send another ResendRequest
            }

            if (!SendRedundantResendRequests && msgSeqNum >= range.BeginSeqNo)
            {
                Log.Log(LogLevel.Information,
                    "Already sent ResendRequest FROM: {BeginSeqNo} TO: {EndSeqNo}. Not sending another",
                    range.BeginSeqNo, range.EndSeqNo);
                return;
            }
        }

        GenerateResendRequest(beginString, msgSeqNum);
    }

    protected void DoTargetTooLow(Message msg, SeqNumType msgSeqNum)
    {
        bool possDupFlag = false;
        if (msg.Header.IsSetField(Fields.Tags.PossDupFlag))
            possDupFlag = msg.Header.GetBoolean(Fields.Tags.PossDupFlag);

        if (!possDupFlag)
        {
            string err = "MsgSeqNum too low, expecting " + _state.NextTargetMsgSeqNum + " but received " + msgSeqNum;
            GenerateLogout(err);
            throw new QuickFIXException(err);
        }

        DoPossDup(msg);
    }

    /// <summary>
    /// Validates a message where PossDupFlag=Y
    /// </summary>
    /// <param name="msg"></param>
    protected void DoPossDup(Message msg)
    {
        // If config RequiresOrigSendingTime=N, then tolerate SequenceReset messages that lack OrigSendingTime (issue #102).
        // (This field doesn't really make sense in this message, so some parties omit it, even though spec requires it.)
        string msgType = msg.Header.GetString(Fields.Tags.MsgType);
        if (msgType == Fields.MsgType.SEQUENCE_RESET && RequiresOrigSendingTime == false)
            return;

        // Reject if messages don't have OrigSendingTime set
        if (!msg.Header.IsSetField(Fields.Tags.OrigSendingTime))
        {
            GenerateReject(msg, FixValues.SessionRejectReason.REQUIRED_TAG_MISSING, Fields.Tags.OrigSendingTime);
            return;
        }

        // Ensure sendingTime is later than OrigSendingTime, else reject and logout
        DateTime origSendingTime = msg.Header.GetDateTime(Fields.Tags.OrigSendingTime);
        DateTime sendingTime = msg.Header.GetDateTime(Fields.Tags.SendingTime);
        System.TimeSpan tmSpan = origSendingTime - sendingTime;

        if (tmSpan.TotalSeconds > 0)
        {
            GenerateReject(msg, FixValues.SessionRejectReason.SENDING_TIME_ACCURACY_PROBLEM);
            GenerateLogout();
        }
    }

    protected void GenerateBusinessMessageReject(Message message, int err, int field)
    {
        string msgType = message.Header.GetString(Tags.MsgType);
        SeqNumType msgSeqNum = message.Header.GetULong(Tags.MsgSeqNum);
        string reason = FixValues.BusinessRejectReason.RejText[err];
        Message reject;
        if (string.CompareOrdinal(SessionID.BeginString, FixValues.BeginString.FIX42) >= 0)
        {
            reject = _msgFactory.Create(SessionID.BeginString, MsgType.BUSINESS_MESSAGE_REJECT);
            reject.SetField(new RefMsgType(msgType));
            reject.SetField(new BusinessRejectReason(err));
        }
        else
        {
            reject = _msgFactory.Create(SessionID.BeginString, MsgType.REJECT);
            char[] reasonArray = reason.ToLower().ToCharArray();
            reasonArray[0] = char.ToUpper(reasonArray[0]);
            reason = new string(reasonArray);
        }
        InitializeHeader(reject);
        reject.SetField(new RefSeqNum(msgSeqNum));
        _state.IncrNextTargetMsgSeqNum();


        reject.SetField(new Text(reason));
        Log.Log(LogLevel.Information, "Reject sent for Message: {MsgSeqNum} Reason: {Reason}", msgSeqNum, reason);
        SendRaw(reject);
    }

    private Message CreateResendRequest(string beginString, SeqNumType startSeqNum, SeqNumType endSeqNum)
    {
        Message resendRequest = _msgFactory.Create(beginString, MsgType.RESEND_REQUEST);
        resendRequest.SetField(new BeginSeqNo(startSeqNum));
        resendRequest.SetField(new EndSeqNo(endSeqNum));
        InitializeHeader(resendRequest);
        return resendRequest;
    }

    internal void GenerateResendRequest(string beginString, SeqNumType msgSeqNum)
    {
        SeqNumType beginSeqNum = _state.NextTargetMsgSeqNum;
        SeqNumType endRangeSeqNum = msgSeqNum - 1;
        SeqNumType endChunkSeqNum;
        if (MaxMessagesInResendRequest > 0)
        {
            endChunkSeqNum = Math.Min(endRangeSeqNum, beginSeqNum + MaxMessagesInResendRequest - 1);
        }
        else
        {
            endRangeSeqNum = BeginStringIsFix42OrAbove(beginString) ? 0ul : 999999ul;
            endChunkSeqNum = endRangeSeqNum;
        }

        Message resendRequest = CreateResendRequest(beginString, beginSeqNum, endChunkSeqNum);
        if (EnableLastMsgSeqNumProcessed)
            resendRequest.Header.SetField(new LastMsgSeqNumProcessed(msgSeqNum));

        if (SendRaw(resendRequest))
        {
            Log.Log(LogLevel.Information, "Sent ResendRequest FROM: {BeginSeqNum} TO: {EndChunkSeqNum}",
                beginSeqNum, endChunkSeqNum);
            _state.SetResendRange(beginSeqNum, endRangeSeqNum, msgSeqNum, resendRequest,
                endChunkSeqNum==0 ? ResendRange.NOT_SET : endChunkSeqNum);
            return;
        }

        Log.Log(LogLevel.Error, "Error sending ResendRequest ({BeginSeqNum} ,{EndChunkSeqNum})",
            beginSeqNum, endChunkSeqNum);
    }

    /// <summary>
    /// Create and send a logon
    /// </summary>
    /// <returns>true of logon was successfully sent</returns>
    internal bool GenerateLogon()
    {
        if (_batchFaulted)
            return false;

        Message logon = _msgFactory.Create(SessionID.BeginString, Fields.MsgType.LOGON);
        logon.SetField(new Fields.EncryptMethod(0));
        logon.SetField(new Fields.HeartBtInt(_state.HeartBtInt));

        if (SessionID.IsFIXT)
            logon.SetField(new Fields.DefaultApplVerID(SenderDefaultApplVerID));
        if (RefreshOnLogon)
            Refresh();
        if (ResetOnLogon && !TryResetState("ResetOnLogon"))
            return false;
        if (ShouldSendReset())
            logon.SetField(new Fields.ResetSeqNumFlag(true));

        InitializeHeader(logon);
        _state.LastReceivedTimeDT = DateTime.UtcNow;
        _state.TestRequestCounter = 0;
        _state.SentLogon = SendRaw(logon);
        return _state.SentLogon;
    }

    protected bool GenerateLogon(Message otherLogon)
    {
        Message logon = _msgFactory.Create(SessionID.BeginString, Fields.MsgType.LOGON);
        logon.SetField(new Fields.EncryptMethod(0));
        logon.SetField(new Fields.HeartBtInt(otherLogon.GetInt(Tags.HeartBtInt)));

        if (SessionID.IsFIXT)
            logon.SetField(new Fields.DefaultApplVerID(SenderDefaultApplVerID));
        if (EnableLastMsgSeqNumProcessed)
            logon.Header.SetField(new Fields.LastMsgSeqNumProcessed(otherLogon.Header.GetULong(Tags.MsgSeqNum)));

        InitializeHeader(logon);
        _state.SentLogon = SendRaw(logon);
        return _state.SentLogon;
    }

    public void GenerateTestRequest(string id)
    {
        Message testRequest = _msgFactory.Create(SessionID.BeginString, Fields.MsgType.TEST_REQUEST);
        InitializeHeader(testRequest);
        testRequest.SetField(new Fields.TestReqID(id));
        SendRaw(testRequest);
    }

    /// <summary>
    /// Send a basic Logout message
    /// </summary>
    /// <returns></returns>
    public void GenerateLogout()
    {
        ImplGenerateLogout();
    }

    /// <summary>
    /// Send a Logout message
    /// </summary>
    /// <param name="text">written into the Text field</param>
    /// <returns></returns>
    private void GenerateLogout(string? text)
    {
        ImplGenerateLogout(text: text);
    }

    /// <summary>
    /// Send a Logout message
    /// </summary>
    /// <param name="other">used to fill MsgSeqNum field, if configuration requires it</param>
    /// <returns></returns>
    private void GenerateLogout(Message other)
    {
        ImplGenerateLogout(other: other);
    }

    /// <summary>
    /// Common implementation for variant GenerateLogout() function interfaces
    /// </summary>
    /// <param name="other">used to fill MsgSeqNum field, if configuration requires it; ignored if null</param>
    /// <param name="text">written into the Text field; ignored if empty/null</param>
    /// <returns></returns>
    private void ImplGenerateLogout(Message? other = null, string? text = null)
    {
        Message logout = _msgFactory.Create(SessionID.BeginString, Fields.MsgType.LOGOUT);
        InitializeHeader(logout);
        if (!string.IsNullOrEmpty(text))
            logout.SetField(new Fields.Text(text));
        if (other is not null && EnableLastMsgSeqNumProcessed)
        {
            try
            {
                logout.Header.SetField(new Fields.LastMsgSeqNumProcessed(other.Header.GetULong(Tags.MsgSeqNum)));
            }
            catch (FieldNotFoundException e)
            {
                Log.Log(LogLevel.Error, e, "Error: No message sequence number: {Other}", other);
            }
        }
        _state.SentLogout = SendRaw(logout);
    }

    public void GenerateHeartbeat()
    {
        Message heartbeat = _msgFactory.Create(SessionID.BeginString, Fields.MsgType.HEARTBEAT);
        InitializeHeader(heartbeat);
        SendRaw(heartbeat);
    }

    public void GenerateHeartbeat(Message testRequest)
    {
        Message heartbeat = _msgFactory.Create(SessionID.BeginString, Fields.MsgType.HEARTBEAT);
        InitializeHeader(heartbeat);
        try
        {
            heartbeat.SetField(new Fields.TestReqID(testRequest.GetString(Fields.Tags.TestReqID)));
            if (EnableLastMsgSeqNumProcessed)
            {
                heartbeat.Header.SetField(new Fields.LastMsgSeqNumProcessed(testRequest.Header.GetULong(Tags.MsgSeqNum)));
            }
        }
        catch (FieldNotFoundException)
        { }
        SendRaw(heartbeat);
    }

    internal void GenerateReject(MessageBuilder msgBuilder, FixValues.SessionRejectReason reason, int field)
    {
        GenerateReject(msgBuilder.RejectableMessage(), reason, field);
    }

    public void GenerateReject(Message message, FixValues.SessionRejectReason reason, int field = 0)
    {
        string beginString = SessionID.BeginString;

        Message reject = _msgFactory.Create(beginString, Fields.MsgType.REJECT);
        reject.ReverseRoute(message.Header);
        InitializeHeader(reject);

        string msgType = message.Header.IsSetField(Fields.Tags.MsgType)
            ? message.Header.GetString(Fields.Tags.MsgType) : "";

        SeqNumType msgSeqNum = 0;
        if (message.Header.IsSetField(Fields.Tags.MsgSeqNum))
        {
            try
            {
                msgSeqNum = message.Header.GetULong(Fields.Tags.MsgSeqNum);
                reject.SetField(new Fields.RefSeqNum(msgSeqNum));
            }
            catch (Exception ex)
            {
                Log.Log(LogLevel.Error, ex, "Exception while setting RefSeqNum: {Exception}", ex);
            }
        }

        if (string.CompareOrdinal(beginString, FixValues.BeginString.FIX42) >= 0)
        {
            if (msgType.Length > 0)
                reject.SetField(new Fields.RefMsgType(msgType));
            if ((FixValues.BeginString.FIX42.Equals(beginString) && reason.Value <= FixValues.SessionRejectReason.INVALID_MSGTYPE.Value)
                || string.CompareOrdinal(beginString, FixValues.BeginString.FIX42) > 0)
            {
                reject.SetField(new Fields.SessionRejectReason(reason.Value));
            }
        }
        if (!MsgType.LOGON.Equals(msgType)
          && !MsgType.SEQUENCE_RESET.Equals(msgType)
          && msgSeqNum == _state.NextTargetMsgSeqNum)
        {
            _state.IncrNextTargetMsgSeqNum();
        }

        if (0 != field || FixValues.SessionRejectReason.INVALID_TAG_NUMBER.Equals(reason))
        {
            if (FixValues.SessionRejectReason.INVALID_MSGTYPE.Equals(reason))
            {
                if (string.CompareOrdinal(SessionID.BeginString, FixValues.BeginString.FIX43) >= 0)
                    PopulateRejectReason(reject, reason.Description);
                else
                    PopulateSessionRejectReason(reject, field, reason.Description, false);
            }
            else
                PopulateSessionRejectReason(reject, field, reason.Description, true);

            Log.Log(LogLevel.Warning, "Message {MsgSeqNum} Rejected: {Reason} (Field={Field})", msgSeqNum, reason.Description, field);
        }
        else
        {
            PopulateRejectReason(reject, reason.Description);
            Log.Log(LogLevel.Error, "Message {MsgSeqNum} Rejected: {Reason}", msgSeqNum, reason.Value);
        }

        if (!_state.ReceivedLogon)
            throw new QuickFIXException("Tried to send a reject while not logged on");

        SendRaw(reject);
    }

    protected void PopulateSessionRejectReason(Message reject, int field, string text, bool includeFieldInfo)
    {
        if (string.CompareOrdinal(SessionID.BeginString, FixValues.BeginString.FIX42) >= 0)
        {
            reject.SetField(new Fields.RefTagID(field));
            reject.SetField(new Fields.Text(text));
        }
        else
        {
            if (includeFieldInfo)
                reject.SetField(new Fields.Text(text + " (" + field + ")"));
            else
                reject.SetField(new Fields.Text(text));
        }
    }

    protected void PopulateRejectReason(Message reject, string text)
    {
        reject.SetField(new Fields.Text(text));
    }

    protected void InitializeHeader(Message m, SeqNumType msgSeqNum = 0)
    {
        _state.LastSentTimeDT = DateTime.UtcNow;
        m.Header.SetField(new Fields.BeginString(SessionID.BeginString));
        m.Header.SetField(new Fields.SenderCompID(SessionID.SenderCompID));
        if (SessionID.IsSet(SessionID.SenderSubID))
            m.Header.SetField(new Fields.SenderSubID(SessionID.SenderSubID));
        if (SessionID.IsSet(SessionID.SenderLocationID))
            m.Header.SetField(new Fields.SenderLocationID(SessionID.SenderLocationID));
        m.Header.SetField(new Fields.TargetCompID(SessionID.TargetCompID));
        if (SessionID.IsSet(SessionID.TargetSubID))
            m.Header.SetField(new Fields.TargetSubID(SessionID.TargetSubID));
        if (SessionID.IsSet(SessionID.TargetLocationID))
            m.Header.SetField(new Fields.TargetLocationID(SessionID.TargetLocationID));

        if (msgSeqNum > 0)
            m.Header.SetField(new Fields.MsgSeqNum(msgSeqNum));
        else
            m.Header.SetField(new Fields.MsgSeqNum(_state.NextSenderMsgSeqNum));

        if (EnableLastMsgSeqNumProcessed && !m.Header.IsSetField(Tags.LastMsgSeqNumProcessed))
            m.Header.SetField(new LastMsgSeqNumProcessed(NextTargetMsgSeqNum - 1));

        InsertSendingTime(m.Header);
    }

    private bool IsFix42OrAbove()
    {
        return BeginStringIsFix42OrAbove(SessionID.BeginString);
    }

    private static bool BeginStringIsFix42OrAbove(string beginString)
    {
        return beginString is not (FixValues.BeginString.FIX40 or FixValues.BeginString.FIX41);
    }

    protected void InsertSendingTime(FieldMap header)
    {
        header.SetField(new Fields.SendingTime(
            DateTime.UtcNow, IsFix42OrAbove() ? TimeStampPrecision : TimePrecision.Second ) );
    }

    protected void Persist(Message message, string messageString)
    {
        if (PersistMessages)
        {
            SeqNumType msgSeqNum = message.Header.GetULong(Fields.Tags.MsgSeqNum);
            string msgType = message.Header.GetString(Fields.Tags.MsgType);
            _state.SetAndIncrNextSenderMsgSeqNum(msgSeqNum, PrepareMessageForStore(msgType, messageString));
        }
        else
        {
            _state.IncrNextSenderMsgSeqNum();
        }
    }

    /// <summary>
    /// Without these, a stored message can't be parsed or gap-filled, so they are never redacted
    /// </summary>
    private static readonly HashSet<int> TagsNeededInStore =
        [Tags.BeginString, Tags.BodyLength, Tags.MsgType, Tags.MsgSeqNum, Tags.CheckSum];

    /// <summary>
    /// Redact sensitive fields (per RedactFieldsInLogs configuration)
    /// in non-resendable messages before they are stored.
    /// </summary>
    /// <param name="msgType"></param>
    /// <param name="messageString"></param>
    /// <returns>the string to store</returns>
    internal string PrepareMessageForStore(string msgType, string messageString)
    {
        if (RedactFieldsInLogs.Length == 0 || IsResendableMsgType(msgType))
            return messageString;

        int[] tags = RedactFieldsInLogs.Where(t => !TagsNeededInStore.Contains(t)).ToArray();
        string redacted = LogAssist.RedactSensitiveFields(messageString, tags, RedactionLogText);
        if (ReferenceEquals(redacted, messageString))
            return messageString; // nothing to redact

        // Rebuild it so BodyLength and CheckSum match the redacted content,
        // so that the stored message will pass validation during resend processing
        // (even though they won't actually be resent)
        Message msg = new();
        msg.FromString(redacted, false, SessionDataDictionary, ApplicationDataDictionary, _msgFactory);
        return msg.ConstructString();
    }

    protected bool IsGoodTime(Message msg)
    {
        if (!CheckLatency)
            return true;

        var sendingTime = msg.Header.GetDateTime(Fields.Tags.SendingTime);
        TimeSpan tmSpan = DateTime.UtcNow - sendingTime;
        return Math.Abs(tmSpan.TotalSeconds) <= MaxLatency;
    }

    private void GenerateSequenceReset(Message receivedMessage, SeqNumType beginSeqNo, SeqNumType endSeqNo)
    {
        string beginString = SessionID.BeginString;
        Message sequenceReset = _msgFactory.Create(beginString, Fields.MsgType.SEQUENCE_RESET);
        InitializeHeader(sequenceReset);
        SeqNumType newSeqNo = endSeqNo;
        sequenceReset.Header.SetField(new PossDupFlag(true));
        InsertOrigSendingTime(sequenceReset.Header, sequenceReset.Header.GetDateTime(Tags.SendingTime));

        sequenceReset.Header.SetField(new MsgSeqNum(beginSeqNo));
        sequenceReset.SetField(new NewSeqNo(newSeqNo));
        sequenceReset.SetField(new GapFillFlag(true));
        if (EnableLastMsgSeqNumProcessed)
        {
            try
            {
                sequenceReset.Header.SetField(new Fields.LastMsgSeqNumProcessed(receivedMessage.Header.GetULong(Tags.MsgSeqNum)));
            }
            catch (FieldNotFoundException e)
            {
                Log.Log(LogLevel.Error, e, "Error: Received message without MsgSeqNum: {ReceivedMessage}",
                    receivedMessage);
            }
        }
        SendRaw(sequenceReset, beginSeqNo);
        Log.Log(LogLevel.Information, "Sent SequenceReset TO: {NewSeqNo}", newSeqNo);
    }

    protected void InsertOrigSendingTime(FieldMap header, DateTime sendingTime)
    {
        header.SetField(new OrigSendingTime(
            sendingTime, IsFix42OrAbove() ? TimeStampPrecision : TimePrecision.Second ) );
    }

    protected void NextQueued()
    {
        while (NextQueued(_state.MessageStore.NextTargetMsgSeqNum))
        {
            // continue
        }
    }

    protected bool NextQueued(SeqNumType num)
    {
        Message? msg = _state.Dequeue(num);

        if (msg is not null)
        {
            Log.Log(LogLevel.Information, "Processing queued message: {Num}", num);

            string msgType = msg.Header.GetString(Tags.MsgType);
            if (msgType.Equals(MsgType.LOGON) || msgType.Equals(MsgType.RESEND_REQUEST))
            {
                _state.IncrNextTargetMsgSeqNum();
            }
            else
            {
                NextMessage(msg.ConstructString());
            }
            _state.LastProcessedMessageWasQueued = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// True for any admin message type except 'n', or also '3' if ResendSessionLevelRejects is enabled
    /// </summary>
    /// <param name="msgType"></param>
    /// <returns></returns>
    internal bool IsResendableMsgType(string msgType)
    {
        return msgType switch
        {
            "0" or "A" or "1" or "2" or "4" or "5" => false,
            "3" => ResendSessionLevelRejects,
            _ => true
        };
    }

    /// <summary>
    /// True for any admin message type except 'n', or also '3' if ResendSessionLevelRejects is enabled
    /// </summary>
    /// <param name="msg"></param>
    /// <returns></returns>
    internal bool IsResendable(Message msg)
    {
        return IsResendableMsgType(msg.Header.GetString(Tags.MsgType));
    }

    /// <summary>
    /// Update the header as needed and send the message
    /// </summary>
    /// <param name="message"></param>
    /// <param name="seqNum">if non-zero, this is a re-send, and this is the original seqNum</param>
    /// <returns></returns>
    protected bool SendRaw(Message message, SeqNumType seqNum = 0UL)
    {
        lock (_sync)
        {
            if (_batchFaulted)
                return false;
            if (_preparingBatch)
                throw new InvalidOperationException("Reentrant send during batch preparation");

            string msgType = message.Header.GetString(Fields.Tags.MsgType);

            InitializeHeader(message, seqNum);

            if (Message.IsAdminMsgType(msgType))
            {
                try
                {
                    Application.ToAdmin(message, SessionID);
                }
                catch (DoNotSend)
                {
                    return false;
                }

                if (MsgType.LOGON.Equals(msgType) && !_state.ReceivedReset)
                {
                    Fields.ResetSeqNumFlag resetSeqNumFlag = new Fields.ResetSeqNumFlag(false);
                    if (message.IsSetField(resetSeqNumFlag))
                        message.GetField(resetSeqNumFlag);
                    if (resetSeqNumFlag.Value)
                    {
                        if (!TryResetState("ResetSeqNumFlag"))
                            return false;
                        message.Header.SetField(new Fields.MsgSeqNum(_state.NextSenderMsgSeqNum));
                    }
                    _state.SentReset = resetSeqNumFlag.Value;
                }
            }
            else
            {
                try
                {
                    Application.ToApp(message, SessionID);
                }
                catch (DoNotSend)
                {
                    return false;
                }
            }

            if (_batchFaulted)
                return false;

            string messageString = message.ConstructString();
            if (0UL == seqNum) // not a resend
                Persist(message, messageString);
            return Send(messageString);
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    public bool Disposed { get; private set; } = false;

    protected virtual void Dispose(bool disposing)
    {
        if (Disposed)
            return;
        if (disposing)
        {
            _state.Dispose();
            lock (Sessions)
            {
                Sessions.Remove(SessionID);
            }
        }
        Disposed = true;
    }

    ~Session() => Dispose(false);
}
