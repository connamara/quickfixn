using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Store;

namespace UnitTests;

[TestFixture]
public sealed class SessionBatchTest
{
    [Test]
    public async Task Concurrent_Admin_Send_Should_Follow_Persisted_Batch_Without_Interleaving()
    {
        // Arrange
        using var fixture = new Fixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var adminStarted = new ManualResetEventSlim();
        fixture.Store.BeforeBatch = () =>
        {
            entered.Set();
            Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
        };

        // Act
        var batch = Task.Run(() => fixture.Session.SendApplicationBatch([Order("a"), Order("b")]));
        Task<bool>? admin = null;
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
            admin = Task.Run(() => { adminStarted.Set(); return fixture.Session.Send(new QuickFix.FIX42.Heartbeat()); });
            Assert.That(adminStarted.Wait(TimeSpan.FromSeconds(10)), Is.True);
        }
        finally
        {
            release.Set();
            await batch.WaitAsync(TimeSpan.FromSeconds(10));
            if (admin is not null)
                await admin.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Assert
        Assert.That(await admin!, Is.True);
        Assert.That(fixture.Transport.Messages.Select(Sequence), Is.EqualTo(new[] {2UL, 3UL, 4UL}));
        Assert.That(fixture.Transport.Messages[^1], Does.Contain("35=0\u0001"));
    }

    [Test]
    public void Reconnect_Should_Preserve_Batch_History_And_Allow_Resend()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.SendApplicationBatch([Order("a"), Order("b")]);
        fixture.Session.Disconnect("test reconnect");
        var transport = new RecordingTransport();
        fixture.Session.SetResponder(transport);
        fixture.Session.Logon();
        fixture.Session.Next();
        fixture.Receive(new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30)), 2);
        Assert.That(fixture.Session.IsLoggedOn, Is.True);
        transport.Messages.Clear();

        // Act
        fixture.Receive(new QuickFix.FIX42.ResendRequest(new BeginSeqNo(2), new EndSeqNo(3)), 3);

        // Assert
        Assert.That(transport.Messages.Select(Sequence), Is.EqualTo(new[] {2UL, 3UL}));
        Assert.That(transport.Messages, Has.All.Contains("43=Y\u0001"));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(5UL));
    }

    [TestCase(1)]
    [TestCase(16)]
    [TestCase(64)]
    public void Batch_Should_Persist_All_Messages_Before_First_Send_And_Preserve_Sequence(int count)
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Transport.BeforeSend = raw => Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(2UL + (ulong)count));
        Message[] orders = [.. Enumerable.Range(0, count).Select(i => Order("order-" + i))];

        // Act
        var result = fixture.Session.SendApplicationBatch(orders, out var timing);

        // Assert
        Assert.That(timing.Started <= timing.LockAcquired, Is.True);
        Assert.That(timing.LockAcquired <= timing.Prepared, Is.True);
        Assert.That(timing.Prepared <= timing.Persisted, Is.True);
        Assert.That(timing.Persisted <= timing.Submitted, Is.True);
        Assert.That(result, Is.All.True);
        Assert.That(fixture.Store.BatchCalls, Is.EqualTo(1));
        Assert.That(fixture.Transport.Messages.Select(Sequence), Is.EqualTo(Enumerable.Range(2, count).Select(i => (ulong)i)));
        Assert.That(fixture.Transport.Messages, Is.EqualTo(fixture.Store.Saved.Values.Skip(1)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Persistence_Failure_Before_Or_After_Write_Should_Send_Nothing_And_Fence_Session(bool afterWrite)
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Store.FailBefore = !afterWrite;
        fixture.Store.FailAfter = afterWrite;

        // Act
        Assert.Throws<IOException>(() => fixture.Session.SendApplicationBatch([Order("a"), Order("b")]));

        // Assert
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Transport.Disconnected, Is.True);
        Assert.That(fixture.Session.Send(Order("later")), Is.False);
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("later")]));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(afterWrite ? 4UL : 2UL));
    }

    [Test]
    public void Transport_Failure_Mid_Batch_Should_Keep_Full_Resend_History_And_Stop_Sending()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Transport.FailAt = 2;

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("a"), Order("b"), Order("c")]));

        // Assert
        Assert.That(fixture.Transport.Messages, Has.Count.EqualTo(1));
        Assert.That(fixture.Store.Saved.Count, Is.EqualTo(4));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(5UL));
        Assert.That(fixture.Transport.Disconnected, Is.True);
        Assert.That(fixture.Session.Send(Order("later")), Is.False);
    }

    [Test]
    public void Callback_Rejection_Should_Not_Consume_Sequence_And_Admin_Should_Follow_Batch()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Application.Outgoing = message => { if (message.GetString(Tags.ClOrdID) == "reject") throw new DoNotSend(); };

        // Act
        var result = fixture.Session.SendApplicationBatch([Order("a"), Order("reject"), Order("b")]);
        Assert.That(fixture.Session.Send(new QuickFix.FIX42.Heartbeat()), Is.True);

        // Assert
        Assert.That(result, Is.EqualTo(new[] {true, false, true}));
        Assert.That(fixture.Transport.Messages.Select(Sequence), Is.EqualTo(new[] {2UL, 3UL, 4UL}));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(5UL));
    }

    [Test]
    public void Reentrant_Send_From_Callback_Should_Fence_Without_Sending_Or_Persisting_Batch()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Application.Outgoing = _ => fixture.Session.Send(new QuickFix.FIX42.Heartbeat());

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("a")]));

        // Assert
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Store.Saved, Has.Count.EqualTo(1));
        Assert.That(fixture.Transport.Disconnected, Is.True);
    }

    [Test]
    public void Resend_Request_Should_Replay_Stored_Batch_With_Original_Sequences()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.SendApplicationBatch([Order("a"), Order("b")]);
        fixture.Transport.Messages.Clear();
        var request = new QuickFix.FIX42.ResendRequest(new BeginSeqNo(2), new EndSeqNo(3));

        // Act
        fixture.Receive(request, 2);

        // Assert
        Assert.That(fixture.Transport.Messages.Select(Sequence), Is.EqualTo(new[] {2UL, 3UL}));
        Assert.That(fixture.Transport.Messages, Has.All.Contains("43=Y\u0001"));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(4UL));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Resetting_Session_Should_Be_Rejected_Before_Any_Batch_Write(bool onDisconnect)
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.ResetOnDisconnect = onDisconnect;
        fixture.Session.ResetOnLogout = !onDisconnect;

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("a")]));

        // Assert
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Store.BatchCalls, Is.EqualTo(0));
    }

    [Test]
    public void Reset_On_Logon_Policy_Should_Allow_Batches_After_Logon()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.ResetOnLogon = true;

        // Act
        var result = fixture.Session.SendApplicationBatch([Order("reset-policy")]);

        // Assert
        Assert.That(result.Single(), Is.True);
        Assert.That(fixture.Store.BatchCalls, Is.EqualTo(1));
        Assert.That(Sequence(fixture.Transport.Messages.Single()), Is.EqualTo(2UL));
    }

    [Test]
    public void Disconnected_Session_Should_Reject_Without_Persisting_And_Send_After_Reconnect()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.Disconnect("test");

        // Act
        Assert.That(fixture.Session.SendApplicationBatch([Order("offline")]).Single(), Is.False);
        Assert.That(fixture.Store.BatchCalls, Is.EqualTo(0));
        var transport = new RecordingTransport();
        fixture.Session.SetResponder(transport);
        fixture.Session.Logon();
        fixture.Session.Next();
        fixture.Receive(new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30)), 2);
        fixture.Store.BatchCalls = 0; // Exclude the reconnect Logon persisted through the same store.
        var result = fixture.Session.SendApplicationBatch([Order("online")]);

        // Assert
        Assert.That(result.Single(), Is.True);
        Assert.That(fixture.Store.BatchCalls, Is.EqualTo(1));
    }

    [TestCase(0)]
    [TestCase(65)]
    public void Invalid_Batch_Size_Should_Leave_Normal_Send_Available(int count)
    {
        // Arrange
        using var fixture = new Fixture();
        Message[] messages = [.. Enumerable.Range(0, count).Select(i => Order(i.ToString()))];

        // Act
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Session.SendApplicationBatch(messages));

        // Assert
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Session.Send(Order("normal")), Is.True);
        Assert.That(Sequence(fixture.Transport.Messages.Single()), Is.EqualTo(2UL));
    }

    [Test]
    public void Null_Batch_Should_Be_Rejected_Without_Disconnecting()
    {
        // Arrange
        using var fixture = new Fixture();

        // Act
        Assert.Throws<ArgumentNullException>(() => fixture.Session.SendApplicationBatch(null!));

        // Assert
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Session.IsLoggedOn, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Invalid_Entry_Should_Be_Rejected_Before_Any_Callback(bool nullEntry)
    {
        // Arrange
        using var fixture = new Fixture();
        var callbacks = 0;
        fixture.Application.Outgoing = _ => callbacks++;
        Message invalid = nullEntry ? null! : new QuickFix.FIX42.Heartbeat();

        // Act
        Assert.Throws<ArgumentException>(() => fixture.Session.SendApplicationBatch([Order("valid"), invalid]));

        // Assert
        Assert.That(callbacks, Is.Zero);
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Session.Send(Order("normal")), Is.True);
    }

    [Test]
    public void Existing_Store_Should_Keep_Normal_Send_And_Reject_Only_Batching()
    {
        // Arrange
        using var fixture = new Fixture(new MemoryStoreFactory());

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("batch")]));
        var sent = fixture.Session.Send(Order("normal"));

        // Assert
        Assert.That(sent, Is.True);
        Assert.That(Sequence(fixture.Transport.Messages.Single()), Is.EqualTo(2UL));
        Assert.That(fixture.Session.MessageStore.NextSenderMsgSeqNum, Is.EqualTo(3UL));
    }

    [Test]
    public void Disabled_Persistence_Should_Reject_Only_Batching()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.PersistMessages = false;

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("batch")]));
        var sent = fixture.Session.Send(Order("normal"));

        // Assert
        Assert.That(sent, Is.True);
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(3UL));
    }

    [Test]
    public void All_Callbacks_Rejected_Should_Not_Persist_Or_Consume_Sequence()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Application.Outgoing = _ => throw new DoNotSend();

        // Act
        var result = fixture.Session.SendApplicationBatch([Order("a"), Order("b")], out var timings);

        // Assert
        Assert.That(result, Is.EqualTo(new[] { false, false }));
        Assert.That(timings, Is.EqualTo(default(ApplicationBatchTimings)));
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(2UL));
        Assert.That(fixture.Session.Send(new QuickFix.FIX42.Heartbeat()), Is.True);
    }

    [TestCase("sequence")]
    [TestCase("admin")]
    [TestCase("logout")]
    [TestCase("nested-batch")]
    [TestCase("reset")]
    [TestCase("exception")]
    public void Invalid_Callback_Should_Fence_Before_Persistence(string change)
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Application.Outgoing = message =>
        {
            switch (change)
            {
                case "sequence": message.Header.SetField(new MsgSeqNum(100)); break;
                case "admin": message.Header.SetField(new MsgType(MsgType.HEARTBEAT)); break;
                case "logout": fixture.Session.Logout(); break;
                case "reset": fixture.Session.Reset("callback reset"); break;
                case "nested-batch": fixture.Session.SendApplicationBatch([Order("nested")]); break;
                default: throw new InvalidOperationException("Callback failure");
            }
        };

        // Act
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("a")]));

        // Assert
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Transport.Disconnected, Is.True);
        Assert.That(fixture.Session.Send(Order("later")), Is.False);
    }

    [Test]
    public void Sequence_Overflow_Should_Fence_Before_Persistence()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Store.NextSenderMsgSeqNum = ulong.MaxValue;

        // Act
        Assert.Throws<OverflowException>(() => fixture.Session.SendApplicationBatch([Order("last")]));

        // Assert
        Assert.That(fixture.Store.BatchCalls, Is.Zero);
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Transport.Disconnected, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Reattaching_Transport_Should_Not_Unfence_Failed_Session(bool resetOnLogon)
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Session.ResetOnLogon = resetOnLogon;
        fixture.Store.FailAfter = true;
        Assert.Throws<IOException>(() => fixture.Session.SendApplicationBatch([Order("uncertain")]));
        fixture.Store.FailAfter = false;
        var transport = new RecordingTransport();
        fixture.Session.SetResponder(transport);

        // Act
        fixture.Session.Logon();
        fixture.Session.Next();
        var sent = fixture.Session.Send("serialized message");

        // Assert
        Assert.That(sent, Is.False);
        Assert.That(transport.Messages, Is.Empty);
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(3UL));
        var stored = new List<string>();
        fixture.Store.Get(2, 2, stored);
        Assert.That(stored, Has.Count.EqualTo(1));
        Assert.Throws<InvalidOperationException>(() => fixture.Session.SendApplicationBatch([Order("later")]));
    }

    [Test]
    public void Reset_After_Failure_Should_Preserve_Uncertain_History()
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Store.FailAfter = true;
        Assert.Throws<IOException>(() => fixture.Session.SendApplicationBatch([Order("uncertain")]));
        var logon = new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30))
        {
            ResetSeqNumFlag = new ResetSeqNumFlag(true)
        };

        // Act
        fixture.Receive(logon, 1);
        Assert.Throws<InvalidOperationException>(() => fixture.Session.Reset("test reset"));
        Assert.That(fixture.Session.GenerateLogon(), Is.False);
        fixture.Session.ResetOnDisconnect = true;
        fixture.Session.Disconnect("second disconnect");

        // Assert
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(3UL));
        var stored = new List<string>();
        fixture.Store.Get(2, 2, stored);
        Assert.That(stored, Has.Count.EqualTo(1));
        Assert.That(fixture.Transport.Messages, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Normal_Send_Callback_Should_Not_Reset_Or_Persist_After_Nested_Batch_Failure(bool admin)
    {
        // Arrange
        using var fixture = new Fixture();
        fixture.Store.FailAfter = true;
        void FailBatch(Message message)
        {
            if (admin || message.GetString(Tags.ClOrdID) == "normal")
                Assert.Throws<IOException>(() => fixture.Session.SendApplicationBatch([Order("uncertain")]));
        }
        Message outgoing;
        if (admin)
        {
            fixture.Application.OutgoingAdmin = FailBatch;
            outgoing = new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30))
            {
                ResetSeqNumFlag = new ResetSeqNumFlag(true)
            };
        }
        else
        {
            fixture.Application.Outgoing = FailBatch;
            outgoing = Order("normal");
        }

        // Act
        var sent = fixture.Session.Send(outgoing);

        // Assert
        var stored = new List<string>();
        fixture.Store.Get(2, 2, stored);
        Assert.That(sent, Is.False);
        Assert.That(stored, Has.Count.EqualTo(1));
        Assert.That(stored.Single(), Does.Contain("11=uncertain\u0001"));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(3UL));
        Assert.That(fixture.Store.BatchCalls, Is.EqualTo(1));
        Assert.That(fixture.Transport.Messages, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Reset_Already_In_Progress_Should_Preserve_History_When_Batch_Fails(bool incomingLogon)
    {
        // Arrange
        using var fixture = new Fixture();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        void PauseReset()
        {
            entered.Set();
            Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
        }
        if (incomingLogon)
            fixture.Application.IncomingAdmin = _ => PauseReset();
        else
            fixture.MessageFactory.BeforeCreate = type => { if (type == MsgType.LOGOUT) PauseReset(); };
        fixture.Store.FailAfter = true;
        var logon = new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30))
        {
            ResetSeqNumFlag = new ResetSeqNumFlag(true)
        };

        // Act
        var reset = Task.Run(() =>
        {
            if (incomingLogon)
                fixture.Receive(logon, 2);
            else
                Assert.Throws<InvalidOperationException>(() => fixture.Session.Reset("concurrent reset"));
        });
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(10)), Is.True);
            Assert.Throws<IOException>(() => fixture.Session.SendApplicationBatch([Order("uncertain")]));
        }
        finally
        {
            release.Set();
            await reset.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // Assert
        var stored = new List<string>();
        fixture.Store.Get(2, 2, stored);
        Assert.That(stored, Has.Count.EqualTo(1));
        Assert.That(fixture.Store.NextSenderMsgSeqNum, Is.EqualTo(3UL));
        Assert.That(fixture.Transport.Messages, Is.Empty);
        Assert.That(fixture.Session.Send(Order("later")), Is.False);
    }

    private static QuickFix.FIX42.NewOrderSingle Order(string id) => new(new ClOrdID(id), new HandlInst('1'), new Symbol("AAPL"), new Side('1'), new TransactTime(DateTime.UtcNow), new OrdType('2'))
    { OrderQty = new OrderQty(1), Price = new Price(.0001m) };
    private static ulong Sequence(string raw) => ulong.Parse(raw.Split('\u0001').Single(field => field.StartsWith("34=", StringComparison.Ordinal))[3..]);

    private sealed class Fixture : IDisposable
    {
        public readonly RecordingStore Store = new();
        public readonly RecordingTransport Transport = new();
        public readonly Application Application = new();
        public readonly RecordingMessageFactory MessageFactory = new();
        public Session Session { get; }
        public Fixture(IMessageStoreFactory? storeFactory = null)
        {
            var id = Guid.NewGuid().ToString("N");
            var settings = new SessionSettings(new StringReader($"""
                [DEFAULT]
                ConnectionType=initiator
                BeginString=FIX.4.2
                StartTime=00:00:00
                EndTime=00:00:00
                UseDataDictionary=N
                HeartBtInt=30
                ResetOnLogon=N
                ResetOnDisconnect=N
                ResetOnLogout=N
                [SESSION]
                SenderCompID=SENDER_{id}
                TargetCompID=TARGET_{id}
                """));
            Session = new SessionFactory(Application, storeFactory ?? Store, messageFactory: MessageFactory).Create(settings.GetSessions().Single(), settings.Get(settings.GetSessions().Single()));
            Session.SetResponder(Transport);
            Session.Logon();
            Session.Next();
            Receive(new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30)), 1);
            Assert.That(Session.IsLoggedOn, Is.True);
            Transport.Messages.Clear();
            Transport.Attempts = 0;
            Store.BatchCalls = 0;
        }
        public void Receive(Message message, int sequence)
        {
            message.Header.SetField(new BeginString("FIX.4.2"));
            message.Header.SetField(new SenderCompID(Session.SessionID.TargetCompID));
            message.Header.SetField(new TargetCompID(Session.SessionID.SenderCompID));
            message.Header.SetField(new MsgSeqNum((ulong)sequence));
            message.Header.SetField(new SendingTime(DateTime.UtcNow));
            Session.Next(message.ConstructString());
        }
        public void Dispose() => Session.Dispose();
    }

    private sealed class Application : IApplication
    {
        public Action<Message>? Outgoing;
        public Action<Message>? IncomingAdmin;
        public Action<Message>? OutgoingAdmin;
        public void FromAdmin(Message message, SessionID id) => IncomingAdmin?.Invoke(message);
        public void FromApp(Message message, SessionID id) { }
        public void OnCreate(SessionID id) { }
        public void OnLogon(SessionID id) { }
        public void OnLogout(SessionID id) { }
        public void ToAdmin(Message message, SessionID id) => OutgoingAdmin?.Invoke(message);
        public void ToApp(Message message, SessionID id) => Outgoing?.Invoke(message);
    }

    private sealed class RecordingMessageFactory : IMessageFactory
    {
        private readonly DefaultMessageFactory _inner = new();
        public Action<string>? BeforeCreate;
        public ICollection<string> GetSupportedBeginStrings() => _inner.GetSupportedBeginStrings();
        public Message Create(string beginString, string msgType)
        {
            BeforeCreate?.Invoke(msgType);
            return _inner.Create(beginString, msgType);
        }
        public Message Create(string beginString, ApplVerID applVerId, string msgType)
            => _inner.Create(beginString, applVerId, msgType);
        public Group? Create(string beginString, string msgType, int correspondingFieldId)
            => _inner.Create(beginString, msgType, correspondingFieldId);
    }

    private sealed class RecordingTransport : IResponder
    {
        public readonly List<string> Messages = [];
        public Action<string>? BeforeSend;
        public int Attempts;
        public int FailAt = int.MaxValue;
        public bool Disconnected;
        public bool Send(string raw)
        {
            BeforeSend?.Invoke(raw);
            if (++Attempts == FailAt) return false;
            Messages.Add(raw);
            return true;
        }
        public void Disconnect() => Disconnected = true;
    }

    private sealed class RecordingStore : MemoryStore, IBatchMessageStore, IMessageStoreFactory
    {
        public readonly SortedDictionary<ulong, string> Saved = [];
        public bool FailBefore;
        public bool FailAfter;
        public int BatchCalls;
        public Action? BeforeBatch;
        public IMessageStore Create(SessionID id) => this;
        public bool SetAndIncrNextSenderMsgSeqNum(ulong sequence, string raw)
        {
            StoreOutgoingBatch(sequence, [raw]);
            return true;
        }
        public void StoreOutgoingBatch(ulong first, IReadOnlyList<string> messages)
        {
            BatchCalls++;
            BeforeBatch?.Invoke();
            if (FailBefore) throw new IOException("Persistence failed before write");
            Assert.That(first, Is.EqualTo(NextSenderMsgSeqNum));
            for (var index = 0; index < messages.Count; index++)
            {
                var sequence = first + (ulong)index;
                Saved.Add(sequence, messages[index]);
                Set(sequence, messages[index]);
            }
            NextSenderMsgSeqNum += (ulong)messages.Count;
            if (FailAfter) throw new IOException("Write applied but acknowledgement lost");
        }
    }
}
