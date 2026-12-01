using NUnit.Framework;
using QuickFix;
using QuickFix.DataDictionary;
using QuickFix.Fields;
using UnitTests.TestHelpers;

namespace UnitTests;

public class DataDictionary_ValidateTests
{
    [Test]
    public void UnsupportedVersionTest() {
        DataDictionary dd = new();
        dd.LoadFIXSpec("FIX44");

        var ex = Assert.Throws<UnsupportedVersion>(delegate {
            DataDictionary.Validate(new Message(), dd, dd, "foobar", "X"); });
        Assert.That(ex!.Message, Does.Contain("Incorrect BeginString (foobar)"));
    }

    [Test]
    public void TagOutOfOrderTest() {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=102|35=B|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "148=headline|33=2|58=line1|58=line2|" +
                         "142=narnia|" +
                         "10=121|").Replace('|', Message.SOH);
        string msgType = "B";
        string beginString = "FIX.4.4";

        Message msg = f.Create(beginString, msgType);
        msg.FromString(msgStr, true, dd, dd, f);

        // Mess the message up to trigger the fail
        msg.SetField(new SenderLocationID("narnia")); // header field in body
        msg.ConstructString(); // recalc checksum
        msg.Validate();

        var ex = Assert.Throws<TagOutOfOrder>(delegate {
            DataDictionary.Validate(msg, dd, dd, "FIX.4.4", "B"); });
        Assert.That(ex!.Message, Does.Contain("Tag specified out of required order"));
    }

    [Test]
    public void ValidateWrongType()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=120|35=D|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "11=clordid|55=sym|54=1|60=20110909-09:09:09.999|40=1|" +
                         "38=failboat|" + // should be a decimal
                         "10=64|").Replace('|', Message.SOH);
        string msgType = "D";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        Assert.That(() => DataDictionary.Validate(message, dd, dd, beginString, msgType),
            Throws.TypeOf<IncorrectDataFormat>());
    }

    [Test]
    public void ValidateWithRepeatingGroupTest()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX42");
        QuickFix.FIX42.MessageFactory f = new QuickFix.FIX42.MessageFactory();

        string msgStr = ("8=FIX.4.2|9=87|35=B|34=3|49=CLIENT1|"
                         + "52=20111012-22:15:55.474|56=EXECUTOR|148=AAAAAAA|"
                         + "33=2|58=L1|58=L2|10=016|").Replace('|', Message.SOH);
        MsgType msgType = Message.IdentifyType(msgStr);
        string beginString = Message.ExtractBeginString(msgStr);

        Message message = f.Create(beginString, msgType.Value);
        message.FromString(msgStr, true, dd, dd, f);

        DataDictionary.Validate(message, dd, dd, beginString, msgType.Value);
    }

    [Test]
    public void ValidateGroupBeginsGroup()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadTestFIXSpec("group_begins_group");

        string msgStr = ("8=FIX.9.9|9=167|35=magic|34=3|49=CLIENT1|52=20111012-22:15:55.474|56=EXECUTOR|"
                         + "1111=mundane|5555=magicfield|6660=1|7770=2|7711=Hoppy|7712=brown|"
                         + "7711=Floppy|7712=white|6661=abracadabra|10=48|").Replace('|', Message.SOH);
        string beginString = Message.ExtractBeginString(msgStr);
        Message msg = new Message(msgStr, dd, dd, false);

        DataDictionary.Validate(msg, dd, dd, beginString, "magic");

        // Verify can retrieve one of the inner groups.
        // (Gotta use generic methods because code isn't generated for this DD)
        Group magicGroup = new Group(6660, 7770, new[] { 7770, 6661 });
        msg.GetGroup(1, magicGroup);
        Group rabbitGroup = new Group(7770, 7711, new[] { 7711, 7722 });
        magicGroup.GetGroup(2, rabbitGroup);

        Assert.That(magicGroup.GetString(6661), Is.EqualTo("abracadabra"));
        Assert.That(rabbitGroup.GetString(7711), Is.EqualTo("Floppy"));
        Assert.That(rabbitGroup.GetString(7712), Is.EqualTo("white"));
    }

    [Test]
    public void ValidateWrongTypeInRepeatingGroup()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=111|35=V|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "262=mdreqid|263=0|264=5|" +
                         "267=1|" + // MDReqGrp
                         "269=failboat|" + // should be a char
                         "146=1|" + // InstrmtMDReqGrp
                         "55=sym|" +
                         "10=91|").Replace('|', Message.SOH);
        string msgType = "V";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        Assert.Throws<IncorrectDataFormat>(() => DataDictionary.Validate(message, dd, dd, beginString, msgType));
    }

    [Test]
    public void ValidateWrongTypeInNestedRepeatingGroup()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=185|35=J|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "70=AllocID|71=0|626=1|857=0|54=1|55=sym|53=1|6=5.5|75=20110909-09:09:09.999|" +
                         "73=1|" + // NoOrders
                         "11=clordid|" +
                         "756=1|" + // NoNested2PartyIDs
                         "757=nested2partyid|" +
                         "759=failboat|" + // supposed to be a int
                         "10=48|").Replace('|', Message.SOH);
        string msgType = "J";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        Assert.Throws<IncorrectDataFormat>(() => DataDictionary.Validate(message, dd, dd, beginString, msgType));
    }

    [Test]
    public void ValidateDateAndTimeFields()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=104|35=W|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "55=sym|268=1|269=0|272=20111012|273=22:15:30.444|10=19|").Replace('|', Message.SOH);
        string msgType = "W";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        DataDictionary.Validate(message, dd, dd, beginString, msgType);
    }

    [Test]
    public void ValidateDateTime_Invalid()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        // intentionally invalid SendingTime (52/DateTime)
        string msgStr = ("8=FIX.4.4|9=91|35=W|34=3|49=sender|52=20110909|56=target|" +
                         "55=sym|268=1|269=0|272=20111012|273=22:15:30.444|10=51|").Replace('|', Message.SOH);
        string msgType = "W";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        Assert.Throws<IncorrectDataFormat>(() => DataDictionary.Validate(message, dd, dd, beginString, msgType));
    }

    [Test]
    public void ValidateDateOnly_Invalid()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        // intentionally invalid MDEntryDate (272/DateOnly)
        string msgStr = ("8=FIX.4.4|9=117|35=W|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "55=sym|268=1|269=0|272=20111012-22:15:30.444|273=22:15:30.444|10=175|")
            .Replace('|', Message.SOH);
        string msgType = "W";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        Assert.Throws<IncorrectDataFormat>(() => DataDictionary.Validate(message, dd, dd, beginString, msgType));
    }

    [Test]
    public void ValidateTimeOnly_Invalid()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        // intentionally invalid MDEntryTime (272/TimeOnly)
        string msgStr = ("8=FIX.4.4|9=113|35=W|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "55=sym|268=1|269=0|272=20111012|273=20111012-22:15:30.444|10=200|").Replace('|', Message.SOH);
        string msgType = "W";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        Assert.Throws<IncorrectDataFormat>(() => DataDictionary.Validate(message, dd, dd, beginString, msgType));
    }

    [Test]
    public void OptionalComponentRequiredField()
    {
        // issue #98 - message erroneously rejected because DD says that
        //   component-required field is missing even though component is not present

        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=77|35=AD|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "568=tradereqid|569=0|10=109|").Replace('|', Message.SOH);
        string msgType = "AD";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        // AD only requires 568 and 569.
        // It has components, but none are required.
        DataDictionary.Validate(message, dd, dd, beginString, msgType);
    }

    [Test]
    public void RequiredComponentRequiredField()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=76|35=7|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "2=AdvId|5=N|4=B|53=1|10=138|").Replace('|', Message.SOH);
        string msgType = "7";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd, f);

        var ex = Assert.Throws<RequiredTagMissing>(() =>
            DataDictionary.Validate(message, dd, dd, beginString, msgType));
        Assert.That(ex!.Field, Is.EqualTo(55));
    }

    [Test] // Issue #66
    public void ValidateMultipleValueStringType()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=99|35=W|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "55=sym|" +
                         "268=1|269=0|270=123.23|271=2|277=A B|" +
                         "10=213|").Replace('|', Message.SOH);
        string msgType = "W";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd);

        DataDictionary.Validate(message, dd, dd, beginString, msgType);
    }

    [Test] // Issue #66
    public void ValidateMultipleValueStringType_Invalid()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX44");
        QuickFix.FIX44.MessageFactory f = new QuickFix.FIX44.MessageFactory();

        string msgStr = ("8=FIX.4.4|9=99|35=W|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
                         "55=sym|" +
                         "268=1|269=0|270=123.23|271=2|277=A 1|" +
                         "10=196|").Replace('|', Message.SOH);
        string msgType = "W";
        string beginString = "FIX.4.4";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd);

        Assert.Throws<IncorrectTagValue>(() => DataDictionary.Validate(message, dd, dd, beginString, msgType));
    }

    [Test] // Issue #282
    public void ValidateTagSpecifiedWithoutAValue()
    {
        DataDictionary dd = new DataDictionary();
        dd.LoadFIXSpec("FIX42");
        QuickFix.FIX42.MessageFactory f = new QuickFix.FIX42.MessageFactory();

        string msgStr = "8=FIX.4.2|9=70|35=B|34=3|49=sender|52=20110909-09:09:09.999|56=target|358=|148=|33=0|10=150|"
            .Replace('|', Message.SOH);
        string msgType = "B";
        string beginString = "FIX.4.2";

        Message message = f.Create(beginString, msgType);
        message.FromString(msgStr, true, dd, dd);

        dd.CheckFieldsHaveValues = true;
        Assert.Throws<NoTagValue>(delegate { DataDictionary.Validate(message, dd, dd, beginString, msgType); });

        dd.CheckFieldsHaveValues = false;
        Assert.DoesNotThrow(delegate { DataDictionary.Validate(message, dd, dd, beginString, msgType); });
    }

    // Issue #68 - required fields inside repeating groups

    private static Message ParseFix44(DataDictionary dd, string msgStr, string msgType)
    {
        QuickFix.FIX44.MessageFactory f = new();
        Message message = f.Create("FIX.4.4", msgType);
        message.FromString(msgStr.Replace('|', Message.SOH), true, dd, dd, f);
        return message;
    }

    [Test]
    public void GroupWithAllRequiredFieldsIsValid()
    {
        DataDictionary dd = new();
        dd.LoadFIXSpec("FIX44");

        // NewOrderList: NoOrders requires ClOrdID, ListSeqNo, Symbol, Side
        Message message = ParseFix44(dd,
            "8=FIX.4.4|9=105|35=E|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "66=list1|394=3|68=1|73=1|11=ord1|67=1|55=IBM|54=1|10=229|", "E");

        Assert.DoesNotThrow(() => DataDictionary.Validate(message, dd, dd, "FIX.4.4", "E"));
    }

    [Test]
    public void GroupMissingRequiredField()
    {
        DataDictionary dd = new();
        dd.LoadFIXSpec("FIX44");

        // NoOrders instance has no ListSeqNo (67)
        Message message = ParseFix44(dd,
            "8=FIX.4.4|9=100|35=E|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "66=list1|394=3|68=1|73=1|11=ord1|55=IBM|54=1|10=004|", "E");

        var ex = Assert.Throws<RequiredTagMissing>(() => DataDictionary.Validate(message, dd, dd, "FIX.4.4", "E"));
        Assert.That(ex!.Field, Is.EqualTo(67));
    }

    [Test]
    public void GroupMissingRequiredNestedGroup()
    {
        DataDictionary dd = new();
        dd.LoadFIXSpec("FIX44");

        // MassQuote: NoQuoteSets instance requires a NoQuoteEntries (295) group
        Message message = ParseFix44(dd,
            "8=FIX.4.4|9=81|35=i|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "117=q1|296=1|302=s1|304=0|10=057|", "i");

        var ex = Assert.Throws<RequiredTagMissing>(() => DataDictionary.Validate(message, dd, dd, "FIX.4.4", "i"));
        Assert.That(ex!.Field, Is.EqualTo(295));
    }

    /// <summary>
    /// Validate a message against spec/test/group_required_fields.xml
    /// </summary>
    private static void ValidateGroupReqMessage(string msgStr)
    {
        DataDictionary dd = new();
        dd.LoadTestFIXSpec("group_required_fields");
        Message message = new();
        message.FromString(msgStr.Replace('|', Message.SOH), true, dd, dd);
        DataDictionary.Validate(message, dd, dd, "FIX.9.9", "greq");
    }

    [Test]
    public void NestedGroupsWithAllRequiredFieldsAreValid()
    {
        Assert.DoesNotThrow(() => ValidateGroupReqMessage(
            "8=FIX.9.9|9=109|35=greq|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "6000=x|6100=1|6101=o1|6102=r|6200=1|6201=i1|6202=r|10=216|"));
    }

    [Test]
    public void GroupMissingRequiredFieldInCustomDD()
    {
        var ex = Assert.Throws<RequiredTagMissing>(() => ValidateGroupReqMessage(
            "8=FIX.9.9|9=89|35=greq|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "6000=x|6100=1|6101=o1|6103=opt|10=063|"));
        Assert.That(ex!.Field, Is.EqualTo(6102));
    }

    [Test]
    public void NestedGroupMissingRequiredField()
    {
        var ex = Assert.Throws<RequiredTagMissing>(() => ValidateGroupReqMessage(
            "8=FIX.9.9|9=102|35=greq|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "6000=x|6100=1|6101=o1|6102=r|6200=1|6201=i1|10=087|"));
        Assert.That(ex!.Field, Is.EqualTo(6202));
    }

    [Test]
    public void SecondGroupInstanceMissingRequiredField()
    {
        // first instance is fine, second has no OuterRequired (6102)
        var ex = Assert.Throws<RequiredTagMissing>(() => ValidateGroupReqMessage(
            "8=FIX.9.9|9=95|35=greq|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "6000=x|6100=2|6101=o1|6102=r|6101=o2|10=002|"));
        Assert.That(ex!.Field, Is.EqualTo(6102));
    }

    [Test]
    public void HeaderGroupMissingRequiredField()
    {
        var ex = Assert.Throws<RequiredTagMissing>(() => ValidateGroupReqMessage(
            "8=FIX.9.9|9=80|35=greq|34=3|49=sender|52=20110909-09:09:09.999|56=target|" +
            "5000=1|5001=h1|6000=x|10=208|"));
        Assert.That(ex!.Field, Is.EqualTo(5002));
    }
}
