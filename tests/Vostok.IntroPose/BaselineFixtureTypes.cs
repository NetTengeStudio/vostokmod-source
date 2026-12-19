// Only the send-result labels are needed by the linked production retry policy.
namespace Vostok.Core;
internal enum SendResult : byte { Sent, Offline, Closing, NotReady, Oversized, Invalid, Faulted, ProtocolMismatch }
