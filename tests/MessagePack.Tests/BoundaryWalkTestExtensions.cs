using System.Buffers;
using MessagePack;

namespace MessagePack.Tests;

// The serializer's side of a processor's boundary walk, for tests that drive TryFindMessageEnd themselves: the
// processor is handed the message from `walked` on (nothing while the message has not reached that far), as
// MessageBoundaryFinder hands it.
static class BoundaryWalkTestExtensions
{
    public static bool Walk(this MessagePackMessageProcessor processor, in ReadOnlySequence<byte> message, ref long walked, ref long state, out long length)
    {
        var unwalked = walked >= message.Length ? message.Slice(message.End) : message.Slice(walked);
        return processor.TryFindMessageEnd(in unwalked, ref walked, ref state, out length);
    }
}
