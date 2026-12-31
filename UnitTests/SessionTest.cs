using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Store;

namespace UnitTests;

[TestFixture]
public class SessionTest : SessionTestBase
{
    private readonly Regex _msRegex = new(@"\.[\d]{1,3}$");
    private readonly Regex _microsecondRegex = new(@"\.[\d]{1,6}$");

    [SetUp]
    public void Setup()
    {
        BaseSetup();
    }

    [Test]
    public void ConditionalTagMissingReject()
    {
        _application.FromAppException = new QuickFix.FieldNotFoundException(61);

        Logon();
        SendNOSMessage();

        Assert.That(SENT_BUSINESS_REJECT(QuickFix.Fields.BusinessRejectReason.CONDITIONALLY_REQUIRED_FIELD_MISSING));
    }

    [Test]
    public void IncorrectTagValueReject()
    {
        _application.FromAppException = new QuickFix.IncorrectTagValue(54);

        Logon();
        SendNOSMessage();
        Assert.That(SENT_REJECT(QuickFix.Fields.SessionRejectReason.VALUE_IS_INCORRECT,54));
    }

    [Test]
    public void UnsupportedMessageReject()
    {
        _application.FromAppException = new QuickFix.UnsupportedMessageType();

        Logon();
        SendNOSMessage();
        Assert.That(SENT_BUSINESS_REJECT());
    }

    [Test]
    public void LogonReject()
    {
        _application.FromAdminException  = new QuickFix.RejectLogon("Failed Logon");
        Logon();

        Assert.That(SENT_LOGOUT());
        Assert.That(DISCONNECTED());
    }

    [Test]
    public void HeartBeatCheckAfterMessageProcess()
    {
        Logon();
        Thread.Sleep(2000);

        SendNOSMessage();
        Assert.That(SENT_HEART_BEAT());
    }

    [Test]
    public void NextResendRequestNoMessagePersist()
    {
        _session!.PersistMessages = false;

        Logon(); //seq 1

        for (int i = 0; i < 3; ++i)
        {
            SendNOSMessage();
        } //seq 4, next is 5

        SendResendRequest(1, 4);
        Assert.That(SENT_SEQUENCE_RESET());
        Assert.That(RESENT(), Is.False);
    }

    [Test]
    public void TestGapFillOnResend()
    {
        // Engineer a gap fill at the beginning of a re-send range, in the middle, and at the end
        Logon(); //seq 1
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
            new QuickFix.Fields.ClOrdID("1"),
            new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
            new QuickFix.Fields.Symbol("IBM"),
            new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
            new QuickFix.Fields.TransactTime(),
            new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        order.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.TargetCompID));
        order.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.SenderCompID));

        SeqNumType[] gapStarts = new[] { 1UL, 5UL, 11UL }; // 1st gap from seq num 1 to 2 is just the Logon message
        SeqNumType[] gapEnds = new[] { 2UL, 8UL, 15UL };
        int orderCount = 0;

        for (SeqNumType msgSeqNum = gapEnds[0]; msgSeqNum < gapStarts[1]; ++msgSeqNum)
        {
            order.Header.SetField(new QuickFix.Fields.MsgSeqNum(msgSeqNum));
            _session!.Send(order);
            ++orderCount;
        } //seq 4, next is 5

        for (SeqNumType msgSeqNum = gapStarts[1]; msgSeqNum < gapEnds[1]; ++msgSeqNum)
        {
            _session!.GenerateHeartbeat();
        } //seq 7, next is 8

        for (SeqNumType msgSeqNum = gapEnds[1]; msgSeqNum < gapStarts[2]; ++msgSeqNum)
        {
            order.Header.SetField(new QuickFix.Fields.MsgSeqNum(msgSeqNum));
            _session!.Send(order);
            ++orderCount;
        } //seq 10, next is 11

        for (SeqNumType msgSeqNum = gapStarts[2]; msgSeqNum < gapEnds[2]; ++msgSeqNum)
        {
            _session!.GenerateHeartbeat();
        } // seq 11 - 14

        _responder.MsgLookup.Clear();
        SendResendRequest(1, 100);

        Assert.That(orderCount, Is.EqualTo(_responder.GetCount(QuickFix.Fields.MsgType.NEWORDERSINGLE)));
        Assert.That(gapStarts.Length, Is.EqualTo(_responder.GetCount(QuickFix.Fields.MsgType.SEQUENCE_RESET)));

        int count = -1;
        foreach (QuickFix.Message sequenceResestMsg in _responder.MsgLookup[QuickFix.Fields.MsgType.SEQUENCE_RESET])
        {
            Assert.That("Y", Is.EqualTo(sequenceResestMsg.GetString(QuickFix.Fields.Tags.GapFillFlag)));
            Assert.That(gapStarts[++count], Is.EqualTo(sequenceResestMsg.Header.GetULong(QuickFix.Fields.Tags.MsgSeqNum)));
            Assert.That(gapEnds[count], Is.EqualTo(sequenceResestMsg.GetInt(QuickFix.Fields.Tags.NewSeqNo)));
        }
    }

    [Test] // Issue #1039
    public void RedactNonResendableMessagesInStore()
    {
        _session!.RedactFieldsInLogs = [Tags.Password, Tags.MsgSeqNum]; // MsgSeqNum must be ignored for the store
        _application.ToAdminAction = msg =>
        {
            if (msg.Header.GetString(Tags.MsgType) == MsgType.LOGON)
                msg.SetField(new Password("secret"));
        };
        Logon(); // _session replies with a Logon, seqnum 1

        // what went out on the wire is untouched
        Assert.That(_responder.MsgLookup[MsgType.LOGON].Last().GetString(Tags.Password), Is.EqualTo("secret"));

        List<string> stored = [];
        _session.MessageStore.Get(1, 1, stored);
        Assert.That(stored, Has.Count.EqualTo(1));
        Assert.That(stored[0], Does.Not.Contain("secret"));
        Assert.That(stored[0], Does.Contain("\u0001554=<redacted>\u0001"));
        Assert.That(stored[0], Does.Contain("\u000134=1\u0001"));

        // BodyLength and CheckSum were recomputed, so it still passes validation
        Assert.DoesNotThrow(() => new QuickFix.Message(stored[0], null, null, true));

        // and a resend still gap-fills over it
        _responder.MsgLookup.Clear();
        SendResendRequest(1, 0);
        Assert.That(SENT_SEQUENCE_RESET(), Is.True);
    }

    [Test] // Issue #1039
    public void DoNotRedactResendableMessagesInStore()
    {
        Assert.That(_session!.ResendSessionLevelRejects, Is.False); // sanity check to confirm the default

        _session!.RedactFieldsInLogs = [Tags.Text];
        string reject = "8=FIX.4.2\u00019=5\u000135=3\u000158=sensitive\u000110=000\u0001";
        string order = "8=FIX.4.2\u00019=5\u000135=D\u000158=sensitive\u000110=000\u0001";

        Assert.That(_session.PrepareMessageForStore(MsgType.NEWORDERSINGLE, order), Is.SameAs(order));

        // not resendable, so redact it
        Assert.That(_session.PrepareMessageForStore(MsgType.REJECT, reject), Is.Not.SameAs(reject));

        // make reject resendable, now it won't redact it
        _session.ResendSessionLevelRejects = true;
        Assert.That(_session.PrepareMessageForStore(MsgType.REJECT, reject), Is.SameAs(reject));
    }

    [Test]
    public void TestResendSessionLevelReject()
    {
        Assert.That(_session!.ResendSessionLevelRejects, Is.False); // check for correct default
        Logon();

        QuickFix.FIX42.Reject reject = new QuickFix.FIX42.Reject(
            new QuickFix.Fields.RefSeqNum(10));

        reject.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.TargetCompID));
        reject.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.SenderCompID));
        _session.Send(reject);

        _responder.MsgLookup.Clear();
        _session.ResendSessionLevelRejects = true;
        SendResendRequest(1, 100);
        Assert.That(_responder.MsgLookup.ContainsKey(QuickFix.Fields.MsgType.REJECT));

        _responder.MsgLookup.Clear();
        _session.ResendSessionLevelRejects = false;
        SendResendRequest(1, 100);
        Assert.That(_responder.MsgLookup.ContainsKey(QuickFix.Fields.MsgType.REJECT), Is.False);
    }

    public void AssertMsInTag(string msgType, int tag, bool shouldHaveMs)
    {
        QuickFix.Message msg = _responder.MsgLookup[msgType].Last();
        string sendingTime = msg.Header.GetString(tag);
        Match m = _msRegex.Match(sendingTime);
        Assert.That(m.Success == shouldHaveMs);
    }

    public void AssertMicrosecondsInTag(string msgType, int tag, bool shouldHaveMicrosecond)
    {
        QuickFix.Message msg = _responder.MsgLookup[msgType].Last();
        string sendingTime = msg.Header.GetString(tag);
        Match m = _microsecondRegex.Match(sendingTime);
        Assert.That(m.Success == shouldHaveMicrosecond);
    }

    [Test]
    public void TestMillisecondsInSendingTimeStamp()
    {
        // MS in timestamp should default to Y
        Assert.That(_session!.TimeStampPrecision == TimePrecision.Millisecond );

        // Ms should show up
        Logon();
        AssertMsInTag(QuickFix.Fields.MsgType.LOGON, QuickFix.Fields.Tags.SendingTime, true);

        // No ms
        _session.TimeStampPrecision = TimePrecision.Second;
        Logon();
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.LOGON].Count == 2);
        AssertMsInTag(QuickFix.Fields.MsgType.LOGON, QuickFix.Fields.Tags.SendingTime, false);

        // Less than FIX42 - no ms in timestamp, even if you tell it to
        _sessionId = new QuickFix.SessionID(QuickFix.FixValues.BeginString.FIX40, "SENDER", "TARGET");
        _session.SessionID = _sessionId;
        _session.TimeStampPrecision = TimePrecision.Millisecond;
        Logon40();
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.LOGON].Count == 3);
        AssertMsInTag(QuickFix.Fields.MsgType.LOGON, QuickFix.Fields.Tags.SendingTime, false);
    }

    [Test]
    public void TestMicrosecondsInSendingTimeStamp()
    {
        // Microseconds in timestamp
        _session!.TimeStampPrecision = TimePrecision.Microsecond;

        // Microseconds should show up
        Logon();
        AssertMicrosecondsInTag(QuickFix.Fields.MsgType.LOGON, QuickFix.Fields.Tags.SendingTime, true);

        // Milliseconds in timestamp
        _session.TimeStampPrecision = TimePrecision.Millisecond;
        Logon();
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.LOGON].Count == 2);
        AssertMsInTag(QuickFix.Fields.MsgType.LOGON, QuickFix.Fields.Tags.SendingTime, true);

        // Less than FIX42 - no microseconds in timestamp, even if you tell it to
        _sessionId = new QuickFix.SessionID(QuickFix.FixValues.BeginString.FIX40, "SENDER", "TARGET");
        _session.SessionID = _sessionId;
        _session.TimeStampPrecision =  TimePrecision.Microsecond;
        Logon40();
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.LOGON].Count == 3);
        AssertMicrosecondsInTag(QuickFix.Fields.MsgType.LOGON, QuickFix.Fields.Tags.SendingTime, false);
    }

    [Test]
    public void TestMillisecondsInOrigSendingTimeStamp()
    {
        // MS in timestamp should default
        Assert.That(_session!.TimeStampPrecision == TimePrecision.Millisecond);

        // Logon first
        Logon();

        // Do a resend request
        SendResendRequest(0, 2);
        AssertMsInTag(QuickFix.Fields.MsgType.SEQUENCERESET, QuickFix.Fields.Tags.OrigSendingTime, true);

        // NO MS
        _session.TimeStampPrecision = TimePrecision.Second;
        SendResendRequest(0, 2);
        AssertMsInTag(QuickFix.Fields.MsgType.SEQUENCERESET, QuickFix.Fields.Tags.OrigSendingTime, false);

        // Less than FIX42 - no ms in timestamp, even if you tell it to
        _sessionId = new QuickFix.SessionID(QuickFix.FixValues.BeginString.FIX40, "SENDER", "TARGET");
        _session.SessionID = _sessionId;
        _session.TimeStampPrecision = TimePrecision.Millisecond;
        SendResendRequest40(0, 2);
        AssertMsInTag(QuickFix.Fields.MsgType.SEQUENCERESET, QuickFix.Fields.Tags.OrigSendingTime, false);
    }

    [Test]
    public void TestMicrosecondsInOrigSendingTimeStamp()
    {
        // Microsecond in timestamp
        _session!.TimeStampPrecision = TimePrecision.Microsecond;

        // Logon first
        Logon();

        // Do a resend request
        SendResendRequest(0, 2);
        AssertMicrosecondsInTag(QuickFix.Fields.MsgType.SEQUENCERESET, QuickFix.Fields.Tags.OrigSendingTime, true);

        // NO MS
        _session.TimeStampPrecision = TimePrecision.Second;
        SendResendRequest(0, 2);
        AssertMicrosecondsInTag(QuickFix.Fields.MsgType.SEQUENCERESET, QuickFix.Fields.Tags.OrigSendingTime, false);

        // Less than FIX42 - no ms in timestamp, even if you tell it to
        _sessionId = new QuickFix.SessionID(QuickFix.FixValues.BeginString.FIX40, "SENDER", "TARGET");
        _session.SessionID = _sessionId;
        _session.TimeStampPrecision = TimePrecision.Microsecond;
        SendResendRequest40(0, 2);
        AssertMicrosecondsInTag(QuickFix.Fields.MsgType.SEQUENCERESET, QuickFix.Fields.Tags.OrigSendingTime, false);
    }

    [Test]
    public void TestLastMsgSeqNumProcessed()
    {
        // Disabled by default
        Assert.That(_session!.EnableLastMsgSeqNumProcessed, Is.False);

        _session.EnableLastMsgSeqNumProcessed = true;

        // Logon
        Logon();
        QuickFix.Message msg = _responder.MsgLookup[QuickFix.Fields.MsgType.LOGON].Last();
        SeqNumType lastSeqNumProcessed = msg.Header.GetULong(QuickFix.Fields.Tags.LastMsgSeqNumProcessed);
        Assert.That(lastSeqNumProcessed == 1);

        // NOS
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
            new QuickFix.Fields.ClOrdID("1"),
            new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
            new QuickFix.Fields.Symbol("IBM"),
            new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
            new QuickFix.Fields.TransactTime(),
            new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        order.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.SenderCompID));
        order.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.TargetCompID));
        order.Header.SetField(new QuickFix.Fields.MsgSeqNum(_seqNum++));
        _session.Send(order);

        msg = _responder.MsgLookup[QuickFix.Fields.MsgType.NEW_ORDER_D].Last();
        lastSeqNumProcessed = msg.Header.GetULong(QuickFix.Fields.Tags.LastMsgSeqNumProcessed);
        Assert.That(lastSeqNumProcessed == 1);
    }

    [Test]
    public void TestLastMsgSeqNumProcessedAfterTooHighLogon()
    {
        // issue #942
        _session!.EnableLastMsgSeqNumProcessed = true;
        _session.NextTargetMsgSeqNum = 666;

        // Logon initiated by session
        _session.GenerateLogon();

        // Logon response with seqnum too high
        var logonMsg = new QuickFix.FIX42.Logon();
        SendLogon(logonMsg, 800);

        // Session responds with a ResendRequest
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.RESEND_REQUEST].Count, Is.EqualTo(1));
        QuickFix.Message rr = _responder.MsgLookup[QuickFix.Fields.MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(rr.Header.GetULong(QuickFix.Fields.Tags.LastMsgSeqNumProcessed), Is.EqualTo(800));
    }

    [Test]
    public void TestMaxMessagesInResendRequest()
    {
        // Default
        Assert.That(_session!.MaxMessagesInResendRequest, Is.EqualTo(0));

        _session.MaxMessagesInResendRequest = 2500;
        // Logon
        Logon();

        // NOS
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
            new QuickFix.Fields.ClOrdID("1"),
            new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
            new QuickFix.Fields.Symbol("IBM"),
            new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
            new QuickFix.Fields.TransactTime(),
            new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        order.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.SenderCompID));
        order.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.TargetCompID));
        order.Header.SetField(new QuickFix.Fields.MsgSeqNum(5005));
        // This will generate resend requests
        _session.Verify(order, true, false);

        // 3 resend requests
        //  2->2501
        //  2502->5001
        //  5002->5005

        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Count == 1);
        QuickFix.Message msg = _responder.MsgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Dequeue();
        Assert.That(msg.GetInt(QuickFix.Fields.Tags.BeginSeqNo), Is.EqualTo(2));
        Assert.That(msg.GetInt(QuickFix.Fields.Tags.EndSeqNo), Is.EqualTo(2501));

        // Jump forward to the end of the resend chunk with a fillgap reset message
        QuickFix.FIX42.SequenceReset reset = new QuickFix.FIX42.SequenceReset();
        reset.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.SenderCompID));
        reset.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.TargetCompID));
        reset.SetField(new QuickFix.Fields.GapFillFlag(true));

        reset.Header.SetField(new QuickFix.Fields.MsgSeqNum(2));
        reset.SetField(new QuickFix.Fields.NewSeqNo(2501));
        _session.Next(reset.ConstructString());

        order.Header.SetField(new QuickFix.Fields.MsgSeqNum(2501));
        _session.Next(order.ConstructString());

        // Should have triggered next resend (2502->5001), check this
        //Console.WriteLine(responder.msgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Count);
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Count == 1);
        msg = _responder.MsgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Dequeue();
        Assert.That(msg.GetInt(QuickFix.Fields.Tags.BeginSeqNo), Is.EqualTo(2502));
        Assert.That(msg.GetInt(QuickFix.Fields.Tags.EndSeqNo), Is.EqualTo(5001));

        // Jump forward to the end of the resend chunk with a fillgap reset message
        reset.Header.SetField(new QuickFix.Fields.MsgSeqNum(2502));
        reset.SetField(new QuickFix.Fields.NewSeqNo(5001));
        _session.Next(reset.ConstructString());

        order.Header.SetField(new QuickFix.Fields.MsgSeqNum(5001));
        _session.Next(order.ConstructString());   // Triggers next resend (5002->5005)

        //Console.WriteLine(responder.msgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Count);
        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Count == 1);
        msg = _responder.MsgLookup[QuickFix.Fields.MsgType.RESENDREQUEST].Dequeue();
        Assert.That(msg.GetInt(QuickFix.Fields.Tags.BeginSeqNo), Is.EqualTo(5002));
        Assert.That(msg.GetInt(QuickFix.Fields.Tags.EndSeqNo), Is.EqualTo(5004));
    }

    [Test]
    public void TestIgnorePossDupInResendRequest()
    {
        // Default is false
        Assert.That(_session!.IgnorePossDupResendRequests, Is.EqualTo(false));

        _session.IgnorePossDupResendRequests = true;
        // Logon
        Logon();

        // NOS
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
            new QuickFix.Fields.ClOrdID("1"),
            new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
            new QuickFix.Fields.Symbol("IBM"),
            new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
            new QuickFix.Fields.TransactTime(),
            new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        order.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.SenderCompID));
        order.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.TargetCompID));
        order.Header.SetField(new QuickFix.Fields.MsgSeqNum(_seqNum++));
        // This will generate resend requests
        _session.Send(order);

        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.NEWORDERSINGLE].Count == 1);

        QuickFix.Message msg = new QuickFix.FIX42.ResendRequest(
            new QuickFix.Fields.BeginSeqNo(1),
            new QuickFix.Fields.EndSeqNo(0));
        msg.Header.SetField(new QuickFix.Fields.PossDupFlag(true));
        SendTheMessage(msg);

        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.NEWORDERSINGLE].Count == 1);
    }

    [Test]
    public void TestDoesSessionExist()
    {
        QuickFix.SessionID invalidSessionId = new QuickFix.SessionID("FIX.4.2", "NOT_SENDER", "NOT_TARGET");
        QuickFix.SessionID validSessionId = new QuickFix.SessionID("FIX.4.2", "SENDER", "TARGET");

        Assert.That(QuickFix.Session.DoesSessionExist(invalidSessionId), Is.EqualTo(false));
        Assert.That(QuickFix.Session.DoesSessionExist(validSessionId), Is.EqualTo(true));
    }

    [Test]
    public void TestSettingNextTargetMsgSeqNum()
    {
        _session!.NextTargetMsgSeqNum = 100;
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(100));
    }

    [Test]
    public void TestSettingNextSenderMsgSeqNum()
    {
        _session!.NextSenderMsgSeqNum = 200;
        Assert.That(_session.NextSenderMsgSeqNum, Is.EqualTo(200));
    }

    [Test]
    public void TestGettingIsInitiator()
    {
        Assert.That(_session2!.IsInitiator, Is.EqualTo(true));
    }

    [Test]
    public void TestGettingIsAcceptor()
    {
        Assert.That(_session2!.IsAcceptor, Is.EqualTo(false));
    }

    [Test]
    public void TestMessageStoreAccessor()
    {
        List<string> messages = new List<string>();

        messages.Clear();
        _session!.MessageStore.Get(0, 100, messages);
        Assert.That(messages.Count, Is.EqualTo(0));

        Logon();

        messages.Clear();
        _session.MessageStore.Get(0, 100, messages);
        Assert.That(messages.Count, Is.EqualTo(1)); // logon response
    }

    [Test]
    public void TestRequiresOrigSendingTime_Y()
    {
        // Under default configuration, session should reject a ResendRequest that lacks OrigSendingTime unset

        // Check default is as expected
        Assert.That(_session!.RequiresOrigSendingTime, Is.EqualTo(true));

        Logon();

        QuickFix.FIX42.SequenceReset sr = new(new QuickFix.Fields.NewSeqNo(5));
        sr.GapFillFlag = new QuickFix.Fields.GapFillFlag(true);
        sr.Header.SetField(new QuickFix.Fields.PossDupFlag(true));

        sr.Header.SetField(new QuickFix.Fields.MsgSeqNum(_seqNum--)); // so it triggers DoTargetTooLow code

        SendTheMessage(sr);

        Assert.That(_responder.MsgLookup[QuickFix.Fields.MsgType.REJECT].Count == 1);
        QuickFix.FIX42.Reject rej =
            (_responder.MsgLookup[QuickFix.Fields.MsgType.REJECT].Peek() as QuickFix.FIX42.Reject)!;
        Assert.That(rej.SessionRejectReason.Value, Is.EqualTo(QuickFix.Fields.SessionRejectReason.REQUIRED_TAG_MISSING));
    }

    [Test]
    public void TestRequiresOrigSendingTime_N()
    {
        // Under OrigSendingTime=N, session will allow ResendRequest that lacks OrigSendingTime
        _session!.RequiresOrigSendingTime = false;

        Logon();

        QuickFix.FIX42.SequenceReset sr = new(new QuickFix.Fields.NewSeqNo(5));
        sr.GapFillFlag = new QuickFix.Fields.GapFillFlag(true);
        sr.Header.SetField(new QuickFix.Fields.PossDupFlag(true));

        sr.Header.SetField(new QuickFix.Fields.MsgSeqNum(_seqNum--)); // so it triggers DoTargetTooLow code

        SendTheMessage(sr);

        Assert.That(_responder.MsgLookup.ContainsKey(QuickFix.Fields.MsgType.REJECT), Is.False);
    }

    [Test]
    public void TestToAppDoNotSend()
    {
        Logon();
        QuickFix.FIX42.NewOrderSingle order = new(
             new QuickFix.Fields.ClOrdID("1"),
             new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
             new QuickFix.Fields.Symbol("IBM"),
             new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
             new QuickFix.Fields.TransactTime(),
             new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        _application.ToAppException = new QuickFix.DoNotSend();
        _session!.Send(order);
        Assert.That(SENT_NOS(), Is.False);
    }

    [Test]
    public void TestToAppResendDoNotSend()
    {
        Logon();
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
             new QuickFix.Fields.ClOrdID("1"),
             new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
             new QuickFix.Fields.Symbol("IBM"),
             new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
             new QuickFix.Fields.TransactTime(),
             new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        _session!.Send(order);
        Assert.That(SENT_NOS(), Is.True);

        _responder.MsgLookup.Remove(QuickFix.Fields.MsgType.NEWORDERSINGLE);
        _application.ToAppException = new QuickFix.DoNotSend();

        SendResendRequest(1, 0);
        Assert.That(SENT_NOS(), Is.False);
    }

    [Test]
    public void TestToAdminDoNotSend()
    {
        Logon();
        QuickFix.FIX42.Reject reject = new();

        _application.ToAdminException = new QuickFix.DoNotSend();
        _session!.Send(reject);
        Assert.That(SENT_REJECT(), Is.False);
    }

    [Test]
    public void TestApplicationExtension()
    {
        var mockApp = new SessionTestSupport.MockApplicationExt();
        _session = new QuickFix.Session(true, mockApp, new MemoryStoreFactory(), _sessionId,
            new QuickFix.DataDictionaryProvider(), new QuickFix.SessionSchedule(_config), 0,
            NullQuickFixLoggerFactory.Instance, new QuickFix.DefaultMessageFactory(), "blah");
        _session.SetResponder(_responder);
        _session.CheckLatency = false;

        Logon();
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
            new QuickFix.Fields.ClOrdID("1"),
            new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
            new QuickFix.Fields.Symbol("IBM"),
            new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
            new QuickFix.Fields.TransactTime(),
            new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));

        order.Header.SetField(new QuickFix.Fields.TargetCompID(_sessionId.SenderCompID));
        order.Header.SetField(new QuickFix.Fields.SenderCompID(_sessionId.TargetCompID));
        order.Header.SetField(new QuickFix.Fields.MsgSeqNum(2));

        _session.Next(order.ConstructString());

        Assert.That(mockApp.InterceptedMessageTypes.Count, Is.EqualTo(2));
        Assert.That(mockApp.InterceptedMessageTypes.Contains(QuickFix.Fields.MsgType.LOGON), Is.True);
        Assert.That(mockApp.InterceptedMessageTypes.Contains(QuickFix.Fields.MsgType.NEWORDERSINGLE), Is.True);
    }

    [Test]
    public void TestRequireLogon()
    {
        QuickFix.FIX42.NewOrderSingle order = new QuickFix.FIX42.NewOrderSingle(
            new QuickFix.Fields.ClOrdID("1"),
            new QuickFix.Fields.HandlInst(QuickFix.Fields.HandlInst.MANUAL_ORDER),
            new QuickFix.Fields.Symbol("IBM"),
            new QuickFix.Fields.Side(QuickFix.Fields.Side.BUY),
            new QuickFix.Fields.TransactTime(),
            new QuickFix.Fields.OrdType(QuickFix.Fields.OrdType.LIMIT));
        // This should cause disconnect, because first message is something other than a logon.
        SendTheMessage(order);
        Assert.That(DISCONNECTED());
    }

    [Test]
    public void TestResendRequestMsgSeqNumNotIgnoredWhenNoPersistance()
    {
        _session!.PersistMessages = false;

        Logon();

        SendNOSMessage();
        SendNOSMessage();

        //The below will trigger a sequence reset
        SendResendRequest(2, 0);

        SendNOSMessage();
        Assert.That(!SENT_RESEND_REQUEST());
    }

    [Test]
    public void TestGenerateResendRequest() {
        _session!.NextTargetMsgSeqNum = 100;

        // <= FIX41
        _session.GenerateResendRequest(QuickFix.FixValues.BeginString.FIX41, 125);
        Assert.That(_responder.GetCount(MsgType.RESEND_REQUEST), Is.EqualTo(1));
        var rr = _responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(rr.GetInt(Tags.BeginSeqNo), Is.EqualTo(100));
        Assert.That(rr.GetInt(Tags.EndSeqNo), Is.EqualTo(999999));

        // >= FIX42
        _session.GenerateResendRequest(QuickFix.FixValues.BeginString.FIX42, 125);
        Assert.That(_responder.GetCount(MsgType.RESEND_REQUEST), Is.EqualTo(1));
        rr = _responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(rr.GetInt(Tags.BeginSeqNo), Is.EqualTo(100));
        Assert.That(rr.GetInt(Tags.EndSeqNo), Is.EqualTo(0));

        // Max resend is set: request is greater than max resend
        _session.MaxMessagesInResendRequest = 100;
        _session.GenerateResendRequest(QuickFix.FixValues.BeginString.FIX42, 225);
        Assert.That(_responder.GetCount(MsgType.RESEND_REQUEST), Is.EqualTo(1));
        rr = _responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(rr.GetInt(Tags.BeginSeqNo), Is.EqualTo(100));
        Assert.That(rr.GetInt(Tags.EndSeqNo), Is.EqualTo(199));

        // Max resend is set: request is lesser than max resend
        _session.GenerateResendRequest(QuickFix.FixValues.BeginString.FIX42, 175);
        Assert.That(_responder.GetCount(MsgType.RESEND_REQUEST), Is.EqualTo(1));
        rr = _responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(rr.GetInt(Tags.BeginSeqNo), Is.EqualTo(100));
        Assert.That(rr.GetInt(Tags.EndSeqNo), Is.EqualTo(174));
    }

    [Test]
    public void TestBasicResendRequest_NoMax() {
        // just a regular boring resend request scenario, when MaxMessagesInResendRequest is unset

        // Setup: Establish connection.  Server sends Seq too high, causing client to ResendRequest.
        Logon();
        SendNOSMessage();
        Assert.That(_session!.NextTargetMsgSeqNum, Is.EqualTo(3));

        SendNOSMessage(6);
        Assert.That(_responder.GetCount(MsgType.RESEND_REQUEST), Is.EqualTo(1));

        var resendRequest = (QuickFix.FIX42.ResendRequest)_responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(resendRequest.BeginSeqNo.Value, Is.EqualTo(3));
        Assert.That(resendRequest.EndSeqNo.Value, Is.EqualTo(0)); // 0 is infinity, but actually we just want until 5
        Assert.That(_session.IsResendRequested, Is.True);

        // Server sends 3 resent messages and 2 new messages
        // (client already got seq=6)
        foreach (SeqNumType i in new[] { 3, 4, 5, 7, 8 }) {
            var msg = CreateNOSMessage(i);
            if (i < 7) {
                msg.Header.SetField(new PossDupFlag(true));
                msg.Header.SetField(new OrigSendingTime(DateTime.MinValue)); // (value doesn't matter for test)
            }
            _session.Next(msg.ConstructString());

            if (i < 5)
                Assert.That(_session.IsResendRequested, Is.True, $"seq num {i}");
            else
                Assert.That(_session.IsResendRequested, Is.False, $"seq num {i}");
        }
    }

    [Test]
    public void TestBasicResendRequest_WithMax() {
        // just a regular boring resend request scenario, when MaxMessagesInResendRequest is configured
        // aka "chunked"

        // Setup: Establish connection.  Server sends Seq too high, causing client to ResendRequest.
        _session!.MaxMessagesInResendRequest = 100;
        Logon();
        SendNOSMessage();
        Assert.That(_session!.NextTargetMsgSeqNum, Is.EqualTo(3));

        SendNOSMessage(6);
        Assert.That(_responder.GetCount(MsgType.RESEND_REQUEST), Is.EqualTo(1));

        var resendRequest =
            (QuickFix.FIX42.ResendRequest)_responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(resendRequest.BeginSeqNo.Value, Is.EqualTo(3));
        Assert.That(resendRequest.EndSeqNo.Value, Is.EqualTo(5));

        Assert.That(_session.IsResendRequested, Is.True);

        // Server sends 3 resent messages and 2 new messages
        // (client already got seq=6)
        foreach (SeqNumType i in new[] { 3, 4, 5, 7, 8 }) {
            var msg = CreateNOSMessage(i);
            if (i < 7) {
                msg.Header.SetField(new PossDupFlag(true));
                msg.Header.SetField(new OrigSendingTime(DateTime.MinValue)); // (value doesn't matter for test)
                _session.Next(msg.ConstructString());
            }
            _session.Next(msg.ConstructString());

            if (i < 5)
                Assert.That(_session.IsResendRequested, Is.True, $"seq num {i}");
            else
                Assert.That(_session.IsResendRequested, Is.False, $"seq num {i}");
        }
    }

    [Test]
    public void TestSequenceResetNoGapFillIsProcessed()
    {
        Assert.That(_session!.IgnorePossDupResendRequests, Is.EqualTo(false));
        Logon();
        SendNOSMessage();
        SendNOSMessage();
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(4));

        QuickFix.FIX42.SequenceReset sr = new(new NewSeqNo(150));
        SendTheMessage(sr);

        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(150));
    }

    [Test]
    public void TestSequenceResetWithGapFillIsProcessed()
    {
        Assert.That(_session!.IgnorePossDupResendRequests, Is.EqualTo(false));
        Logon();
        SendNOSMessage();
        SendNOSMessage();
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(4));

        QuickFix.FIX42.SequenceReset sr = new(new NewSeqNo(150));
        sr.GapFillFlag = new GapFillFlag(true);
        SendTheMessage(sr);

        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(150));
    }

    [Test]
    public void TestSequenceResetDuringResendRequestIsProcessed()
    {
        Assert.That(_session!.IgnorePossDupResendRequests, Is.EqualTo(false));
        _session.RequiresOrigSendingTime = false; // default is true
        Logon();
        SendNOSMessage(); // seq 2
        SendNOSMessage(10); // causes ResendRequest to be sent
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(3));

        var resendRequest =
            (QuickFix.FIX42.ResendRequest)_responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(resendRequest.BeginSeqNo.Value, Is.EqualTo(3));
        Assert.That(resendRequest.EndSeqNo.Value, Is.EqualTo(0));

        // Resend & GapFill through seq=9
        SendNOSMessage(3);
        SendNOSMessage(4);
        QuickFix.FIX42.SequenceReset sr = new(new NewSeqNo(9));
        SendTheMessage(sr, 5);
        SendNOSMessage(9);

        // We already processed 10, so the next one is 11
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(11));
    }

    [Test]
    public void TestObeyGapFillIfItReplacesAMessageOffTheQueue()
    {
        // issue #309: If GapFill has the same seqno of a message that was
        //   processed off the queue, obey it anyway

        Assert.That(_session!.IgnorePossDupResendRequests, Is.EqualTo(false));
        _session.RequiresOrigSendingTime = false; // default is true
        Logon();
        SendNOSMessage(); // seq 2

        QuickFix.FIX42.Heartbeat hb = new();
        SendTheMessage(hb, 5); // seq=5, causes ResendRequest to be sent

        // Verify the ResendRequest that was just sent
        var resendRequest =
            (QuickFix.FIX42.ResendRequest)_responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(resendRequest.BeginSeqNo.Value, Is.EqualTo(3));
        Assert.That(resendRequest.EndSeqNo.Value, Is.EqualTo(0));

        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(3));
        Assert.That(_session.IsResendRequested);

        // Resends
        SendNOSMessage(3, possDupFlag: true);
        SendNOSMessage(4, possDupFlag: true);
        // Now the session processes the Heartbeat/seq=5 from its queue.
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(6));

        // But the counterparty still needs to resend the seq=5!
        // The 5 is a Heartbeat, an admin message, so it's a gapfill.
        // The gapfill goes to 7, omitting ever sending a 6.
        QuickFix.FIX42.SequenceReset sr = new(new NewSeqNo(7));
        sr.Header.SetField(new PossDupFlag(true));
        sr.SetField(new GapFillFlag(true));
        SendTheMessage(sr, 5);

        // Even though client already processed the original Heartbeat/seq=5,
        //   it must not discard the GapFill 5.
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(7));
    }

    public void TestResendRequestGapFillBeforeFinish() {
        // Setup: Establish connection.  Server sends Seq too high, causing client to ResendRequest.
        Logon();
        SendNOSMessage();
        Assert.That(_session!.NextTargetMsgSeqNum, Is.EqualTo(3));
        SendNOSMessage(8);

        var resendReq = _responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(resendReq.GetULong(Tags.BeginSeqNo), Is.EqualTo(3));
        Assert.That(resendReq.GetULong(Tags.EndSeqNo), Is.EqualTo(0));
        Assert.That(_session.IsResendRequested);
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(3));

        // Server sends gapfill to cover 3-6...
        var seqReset = new QuickFix.FIX42.SequenceReset(new NewSeqNo(7));
        seqReset.GapFillFlag = new GapFillFlag(true);
        SendTheMessage(seqReset);
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(7));

        // ...then resends 7 to complete the ResendRequest.
        var nos = CreateNOSMessage(7);
        nos.Header.SetField(new PossDupFlag(true));
        nos.Header.SetField(new OrigSendingTime(DateTime.MinValue));
        _session.Next(nos.ConstructString());

        // After 7, the client processes 8 from its backlog queue.
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(9));
    }

    [Test]
    public void TestResendRequestGapFillToFinish() {
        // Setup: Establish connection.  Server sends Seq too high, causing client to ResendRequest.
        Logon();
        SendNOSMessage();
        Assert.That(_session!.NextTargetMsgSeqNum, Is.EqualTo(3));
        SendNOSMessage(8);

        var resendReq = _responder.MsgLookup[MsgType.RESEND_REQUEST].Dequeue();
        Assert.That(resendReq.GetULong(Tags.BeginSeqNo), Is.EqualTo(3));
        Assert.That(resendReq.GetULong(Tags.EndSeqNo), Is.EqualTo(0));
        Assert.That(_session.IsResendRequested);
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(3));

        // Server sends gapfill to cover 3-7, which completes the ResendRequest.
        // Then client processes 8 from its backlog queue.
        var seqReset = new QuickFix.FIX42.SequenceReset(new NewSeqNo(8));
        seqReset.GapFillFlag = new GapFillFlag(true);
        SendTheMessage(seqReset);
        // After the seqReset, engine processes 8 from the queue
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(9));
        Assert.That(_session.IsResendRequested, Is.False);
    }

    [Test]
    public void TestIsResendableMsgType()
    {
        // default admin-ish set (but not n)
        Assert.That(_session!.ResendSessionLevelRejects, Is.False);
        foreach (char msgTypeChar in "0A12345")
            Assert.That(_session.IsResendableMsgType(msgTypeChar.ToString()), Is.False, $"failed for {msgTypeChar}");

        // anything else is resendable
        foreach (string msgType in new[] { "n", "Ax", "3x", "whatev" })
            Assert.That(_session.IsResendableMsgType(msgType), Is.True, $"failed for {msgType}");

        // alt config
        _session.ResendSessionLevelRejects = true;
        Assert.That(_session.IsResendableMsgType("3"), Is.True);
    }

    [Test]
    public void TestIsResendable()
    {
        // don't need an exhaustive test, TestIsResendableMsgType() does that

        Message msg = new(); // unset msgType, shouldn't happen in practice
        Assert.Throws<FieldNotFoundException>(() => _session!.IsResendable(msg));

        msg.Header.SetField(new StringField(35, "0")); // Heartbeat
        Assert.That(_session!.IsResendable(msg), Is.False);

        msg.Header.SetField(new StringField(35, "whatev"));
        Assert.That(_session!.IsResendable(msg), Is.True);
    }
}

