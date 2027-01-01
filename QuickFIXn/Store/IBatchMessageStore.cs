using System.Collections.Generic;

namespace QuickFix.Store;

/// <summary>
/// Optional message-store capability for persisting an ordered outgoing batch in one operation.
/// Existing IMessageStore implementations do not need to implement this interface.
/// </summary>
public interface IBatchMessageStore : IMessageStore
{
    /// <summary>
    /// Stores the exact serialized messages under consecutive sequence numbers and advances
    /// NextSenderMsgSeqNum to firstSequence + messages.Count before returning successfully.
    /// </summary>
    /// <param name="firstSequence">Must match the store's current NextSenderMsgSeqNum.</param>
    /// <param name="messages">Nonempty serialized application messages in sequence order.</param>
    /// <remarks>
    /// The stored messages must be available through Get for resend. Completion must provide the
    /// same persistence guarantees as the store's single-message operations; this interface does
    /// not itself guarantee disk flush or replication. Implementations must reject a sequence
    /// mismatch and report every failure by throwing, including an uncertain acknowledgement.
    /// A failed operation may have partially or fully applied. The caller disables the session
    /// rather than retrying, so implementations must preserve history for reconciliation.
    /// This call is serialized with normal outgoing sends by the session, but implementations
    /// must still coordinate with incoming sequence updates and other store access.
    /// </remarks>
    void StoreOutgoingBatch(SeqNumType firstSequence, IReadOnlyList<string> messages);
}
