[![QuickFIX/N][1]](http://quickfixn.org)

![Build status](https://github.com/connamara/quickfixn/actions/workflows/dotnet.yml/badge.svg)
[![NuGet Version](https://img.shields.io/nuget/v/QuickFIXn.Core)](https://www.nuget.org/packages/QuickFIXn.Core/)

For tutorials on how to use QuickFIX/n, visit the [website](http://quickfixn.org/tutorial/creating-an-application.html).

This README is about setting up your system to do QuickFIX/n
development.

System Setup
------------

* This project uses .NET 8 starting with version 1.13.

* All scripts are in Powershell, and should work on both Windows and Unix-based platforms.


Code Generation
---------------
DDTool is a C#-based tool for analyzing DataDictionary files and
regenerating the source for message and field classes.

Check out the DDTool directory to learn more, or you can just run this script:

```
pwsh scripts\Generate-Message-Sources.ps1
```


Build and Test
--------------
It is assumed that developers know how to use `dotnet` cli tools
or their IDE of choice.

The simplest spin-up instructions are:
* `dotnet build` - to build
* `dotnet test` - to run all unit and acceptance tests (which use NUnit)

To run *only* UTs or *only* ATs:
* `dotnet test UnitTests`
* `dotnet test AcceptanceTests`

To get more detail in the test ouput:
* `dotnet test -l "console;verbosity=detailed" AcceptanceTest`

To run a specific suite, use ``--filter``, e.g.
* `dotnet test --filter Fix44Test AcceptanceTest`
(`Fix44Test` is the `TestCaseSource` function in Fix44.cs)

AcceptanceTest logs are output to `bin/Debug/net<NN>/log`.


Outgoing application batches
----------------------------

Applications with a custom store implementing `QuickFix.Store.IBatchMessageStore`
can call `Session.SendApplicationBatch(messages)` to combine outgoing persistence.
Existing `IMessageStore` implementations and `Session.Send` callers need no changes.
The built-in stores do not implement this optional capability.

The call accepts 1–64 application messages already available to send. It does not
wait for more messages or introduce a batching timer. The bound limits how many
callbacks and transport submissions one call holds under the session send lock.
`PersistMessages` must be enabled and `ResetOnDisconnect` and `ResetOnLogout` must
be disabled. A logged-off, disabled, or out-of-session-time session returns false
for every input without persisting anything. Administrative messages continue
to use `Send` and cannot be included in the batch.

For each application message, the session assigns a sequence number, calls
`ToApp`, and serializes the result. `DoNotSend` skips that input without consuming
a sequence number. Callbacks must not send recursively or change the assigned
sequence or turn an application message into an administrative message. The
input collection and message objects must not be modified concurrently.
The session persists all accepted messages and the next sender sequence in one
store call before submitting any of those messages to the transport. Ordinary
sends from other threads cannot interleave with this operation.

The returned array corresponds to the inputs. A true entry means the transport
accepted the message; it does not confirm counterparty receipt or execution.
The overload with `out ApplicationBatchTimings` provides `Stopwatch` timestamps
for lock acquisition, preparation, persistence, and final transport submission.
Subtract adjacent timestamps and divide by `Stopwatch.Frequency` for seconds.
Timings are default when no messages were submitted.

Store implementations must retain exact serialized messages for `Get`/resend,
advance `NextSenderMsgSeqNum` before acknowledging success, and throw on every
failure, including uncertain acknowledgement. Durability remains defined by
the underlying store's guarantees. Batching does not itself add disk flushing
or replication. Implementations must coordinate with incoming store updates.

An exception during preparation, persistence, or transport submission disables
and disconnects the session and prevents further sends from that instance.
History may be partially or fully persisted and some messages may already have
reached the counterparty. Do not retry the batch blindly: reconcile history and
sequence numbers before creating a replacement session. Reattaching a responder
does not clear this state. Logon and incoming/timer processing stop on the failed
instance, and session reset is rejected to retain reconciliation history. Reset
operations already in progress recheck this state under the send lock before
erasing history, including when a callback overlaps a failed batch.
Stop its initiator/acceptor before replacing the session. Invalid arguments or unsupported store/settings are
rejected before preparation and do not disable the session.


Credits
-------

![Connamara Systems](http://quickfixn.org/web/public/images/Connamara-Logo.png)

QuickFIXn is maintained and funded by [Connamara](http://connamara.com).

The names and logos for Connamara are trademarks of Connamara Systems, LLC.

Licensing
---------

This software is available under the QuickFIX Software License. Please see the [LICENSE](LICENSE) for the terms specified by the QuickFIX Software License.

[1]: http://quickfixn.org/web/public/images/qfn-logo/QuickFIX-n_logo-small.png
