namespace Kvytok.Worker;

/// <summary>
/// Bound from the "FaultInjection" section. Off unless set, and nothing deployed sets it: it exists so a
/// test can lose acknowledgements on purpose (tests/load/lost-ack.sh, docs/load-test.md).
/// </summary>
public sealed class FaultInjectionOptions
{
    public const string Section = "FaultInjection";

    /// <summary>
    /// While a message's delivery count is at most this, a message the handler finished is not
    /// completed: the worker acts as if it had died after the commit and before the acknowledgement,
    /// and the broker delivers the message again. Zero is off. Keep it below the queue's maximum
    /// delivery count, or the messages end up in the dead-letter queue instead of being completed.
    /// </summary>
    public int SkipAckUpToDelivery { get; set; }

    public bool Enabled => SkipAckUpToDelivery > 0;
}

/// <summary>
/// Thrown after a message was handled and committed, to leave it unsettled. The processor abandons a
/// message whose handler throws, so the effect is the one a lost acknowledgement has: the work is
/// done and the message comes back.
/// </summary>
public sealed class SimulatedLostAckException(string messageId, int deliveryCount)
    : Exception($"Fault injection: message {messageId} was handled on delivery {deliveryCount} and its acknowledgement dropped.");
