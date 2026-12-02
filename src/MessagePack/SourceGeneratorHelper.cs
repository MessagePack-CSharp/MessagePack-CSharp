using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace MessagePack;

/// <summary>
/// Support methods for source-generated formatters, not part of the general-purpose API.
/// They write and read the circular-reference back-reference token and capture and replay <see cref="MessagePackUnknownMembers"/>.
/// A hand-written formatter for such a type may use them alongside the SerializeState and DeserializeState tracking methods.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SourceGeneratorHelper
{
    // fixext4 + type + 4-byte id, the widest back-reference token
    const int MaxCircularReferenceBackReferenceLength = 6;

    extension<TWriteBuffer>(ref TWriteBuffer buffer)
        where TWriteBuffer : struct, IWriteBuffer
#if NET9_0_OR_GREATER
        , allows ref struct
#endif
    {
        /// <summary>Writes a circular-reference back-reference as fixext1, fixext2 or fixext4, whichever is the smallest that holds the id.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void WriteCircularReferenceBackReference(uint referenceId)
        {
            ref var destination = ref buffer.GetReference(MaxCircularReferenceBackReferenceLength);
            Unsafe.Add(ref destination, 1) = unchecked((byte)ThisLibraryExtensionTypeCodes.CircularReference);
            if (referenceId <= byte.MaxValue)
            {
                destination = MessagePackCode.FixExt1;
                Unsafe.Add(ref destination, 2) = (byte)referenceId;
                buffer.Advance(3);
                return;
            }
            if (referenceId <= ushort.MaxValue)
            {
                destination = MessagePackCode.FixExt2;
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 2), MessagePackEndian.ToBigEndian((ushort)referenceId));
                buffer.Advance(4);
                return;
            }
            destination = MessagePackCode.FixExt4;
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref destination, 2), MessagePackEndian.ToBigEndian(referenceId));
            buffer.Advance(6);
        }

        /// <summary>
        /// Replays captured string-keyed members after the declared members, each key as a str header plus the original utf8 and each value verbatim.
        /// The map header written earlier must already include <see cref="MessagePackUnknownMembers.Count"/>.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void WriteUnknownStringKeyed(MessagePackUnknownMembers members) => buffer.WriteUnknownStringKeyed(members, Array.Empty<byte[]>());

        /// <summary>
        /// The single-argument overload for a type whose declared keys are
        /// <paramref name="declaredKeysUtf8"/>: a packet transplanted from another type can hold one of them, and
        /// replaying it would write the key twice into a map the type's own reader rejects, so it fails loud instead
        /// (the array form's rule for an entry at a declared index).
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void WriteUnknownStringKeyed(MessagePackUnknownMembers members, byte[][] declaredKeysUtf8)
        {
            // A packet is settable and therefore transplantable across types. An array-mode packet replayed into
            // a map would silently corrupt the output.
            if (!members.IsMap)
            {
                throw new MessagePackSerializationException("This MessagePackUnknownMembers packet was constructed for array-format (int-keyed) capture and cannot be replayed by a map-format (string-keyed) type.");
            }
            foreach (var entry in members.Entries)
            {
                foreach (var declared in declaredKeysUtf8)
                {
                    if (declared.AsSpan().SequenceEqual(entry.KeyUtf8))
                    {
                        throw new MessagePackSerializationException($"This MessagePackUnknownMembers packet holds the key \"{System.Text.Encoding.UTF8.GetString(declared)}\", which is a declared member of the type replaying it (a packet transplanted from another type); the map would carry the key twice.");
                    }
                }
                buffer.WriteString(entry.KeyUtf8!);
                buffer.WriteRaw(entry.Value);
            }
        }

        /// <summary>
        /// Writes the array element for a key hole, an index inside the declared key range with no member.
        /// The packet's next entry is replayed when it sits at <paramref name="index"/>, advancing <paramref name="replayedCount"/>; otherwise nil is written.
        /// Entries ascend by index, so one cursor walks every hole in key order.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void WriteUnknownIntKeyedHole(MessagePackUnknownMembers? members, ref int replayedCount, int index)
        {
            if (members is not null && replayedCount < members.Entries.Count)
            {
                var entry = members.Entries[replayedCount];
                if (entry.Index == index)
                {
                    buffer.WriteRaw(entry.Value);
                    replayedCount++;
                    return;
                }
                // Ascending entries make a lower index a passed-over one, which means a map-mode packet
                // (string-keyed entries carry Index -1) or a transplanted packet whose entry sits at a declared key
                // of this type. Fail loud either way.
                if (entry.Index < index)
                {
                    throw members.IsMap
                        ? new MessagePackSerializationException("This MessagePackUnknownMembers packet was constructed for map-format (string-keyed) capture and cannot be replayed by an array-format (int-keyed) type.")
                        : new MessagePackSerializationException("This MessagePackUnknownMembers packet holds entries at indices that are declared keys of the type replaying it.");
                }
            }
            buffer.WriteNil();
        }

        /// <summary>
        /// Replays captured int-keyed members as the array's trailing elements starting at <paramref name="declaredCount"/>, with nil for gaps between captured indices.
        /// <paramref name="replayedCount"/> skips the entries <see cref="WriteUnknownIntKeyedHole"/> already replayed into key holes.
        /// The array header written earlier must be <see cref="GetUnknownArrayCount"/>.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void WriteUnknownIntKeyed(MessagePackUnknownMembers members, int declaredCount, int replayedCount = 0)
        {
            if (members.IsMap)
            {
                throw new MessagePackSerializationException("This MessagePackUnknownMembers packet was constructed for map-format (string-keyed) capture and cannot be replayed by an array-format (int-keyed) type.");
            }
            var next = declaredCount;
            var entries = members.Entries;
            for (var i = replayedCount; i < entries.Count; i++)
            {
                var entry = entries[i];
                // An entry still unreplayed below the declared width sits at a declared key of this type (every hole
                // was offered the cursor first), so a transplanted packet colliding with a member value fails loud
                // here instead of corrupting the output.
                if (entry.Index < next)
                {
                    throw new MessagePackSerializationException("This MessagePackUnknownMembers packet holds entries at indices that are declared keys of the type replaying it.");
                }
                for (; next < entry.Index; next++)
                {
                    buffer.WriteNil();
                }
                buffer.WriteRaw(entry.Value);
                next++;
            }
        }
    }

    /// <summary>Array header count for a type with int-keyed unknown members, the declared width extended to cover the captured indices.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static int GetUnknownArrayCount(MessagePackUnknownMembers? members, int declaredCount) =>
        members is null ? declaredCount : members.GetArrayCount(declaredCount);

    /// <summary>
    /// Asks the runtime for stack, and throws the <see cref="MessagePackSerializationException"/> of
    /// <see cref="SerializeState.Enter"/> and <see cref="DeserializeState.Enter"/> when the thread is running out of it.
    /// Those ask every 16th level, which is enough for ordinary frames; a generated formatter whose frame is large
    /// (a type of many or large members) calls this on every level, after Enter and before it descends.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void EnsureStack() => StackGuard.Probe();

    /// <summary>Throws the duplicate-map-key <see cref="MessagePackSerializationException"/> for a string-keyed member seen twice in one map.</summary>
    // one call site per declared member in every generated map reader; the shared thrower keeps the string literal
    // and the newobj out of each key leaf
    [EditorBrowsable(EditorBrowsableState.Never)]
    [DoesNotReturn]
    public static void ThrowDuplicateMapKey() => MessagePackSerializationException.ThrowDuplicateMapKey();

    /// <summary>Throws the truncated-payload <see cref="MessagePackSerializationException"/> for a string map key whose bytes are not all present.</summary>
    // the generated key loop compares utf8 in place, so a TryGetSpan miss is the one truncation the foundation
    // does not report itself; one call site per generated map reader
    [EditorBrowsable(EditorBrowsableState.Never)]
    [DoesNotReturn]
    public static void ThrowUnexpectedEndOfMapKey() => throw new MessagePackSerializationException("Unexpected end of data while reading a map key.");

    /// <summary>Throws the nil error of <see cref="Formatters.EnumAsStringFormatter{TWriteBuffer, TReadBuffer, T}"/> for a generated enum name formatter.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [DoesNotReturn]
    public static void ThrowUnexpectedNilWhileDeserializing<T>() => MessagePackSerializationException.ThrowUnexpectedNilWhileDeserializing<T>();

    /// <summary>Throws the unknown-name error of <see cref="Formatters.EnumAsStringFormatter{TWriteBuffer, TReadBuffer, T}"/> for a generated enum name formatter.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [DoesNotReturn]
    public static void ThrowInvalidEnumName<T>(string name) => MessagePackSerializationException.ThrowInvalidEnumName<T>(name);

    // No-box bridges to explicit IMessagePackSerializationCallbackReceiver implementations on structs. The constrained
    // call through the type parameter dispatches on the value's address, so callback mutations land in the caller's
    // local without the box round-trip.

    /// <summary>Invokes <see cref="IMessagePackSerializationCallbackReceiver.OnBeforeSerialize"/> on a struct without boxing.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void OnBeforeSerialize<T>(ref T value)
        where T : struct, IMessagePackSerializationCallbackReceiver
        => value.OnBeforeSerialize();

    /// <summary>Invokes <see cref="IMessagePackSerializationCallbackReceiver.OnAfterDeserialize"/> on a struct without boxing.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void OnAfterDeserialize<T>(ref T value)
        where T : struct, IMessagePackSerializationCallbackReceiver
        => value.OnAfterDeserialize();

    extension<TReadBuffer>(ref TReadBuffer buffer)
        where TReadBuffer : struct, IReadBuffer
#if NET9_0_OR_GREATER
        , allows ref struct
#endif
    {
        /// <summary>
        /// Consumes a circular-reference back-reference and returns its id.
        /// Returns false without consuming anything when the next token is something else. A token with a payload width other than 1, 2 or 4 bytes throws.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool TryReadCircularReferenceBackReference(out uint referenceId)
        {
            if (!buffer.TryReadExtHeader(ThisLibraryExtensionTypeCodes.CircularReference, out var dataLength))
            {
                referenceId = 0;
                return false;
            }
            // TryReadExtHeader proved dataLength fits in BytesRemaining, so TryGetSpan (which stitches straddles)
            // can only fail on a broken buffer implementation.
            if (!buffer.TryGetSpan(dataLength, out var span))
            {
                throw new MessagePackSerializationException("Unexpected end of data while reading a circular-reference back-reference");
            }
            referenceId = dataLength switch
            {
                1 => span[0],
                2 => BinaryPrimitives.ReadUInt16BigEndian(span),
                4 => BinaryPrimitives.ReadUInt32BigEndian(span),
                _ => throw MessagePackSerializationException.ThrowMalformedCircularReferenceWidth(dataLength),
            };
            buffer.Advance(dataLength);
            return true;
        }

        /// <summary>
        /// Captures one unknown string-keyed member into <paramref name="members"/>, creating the packet on first use.
        /// The key bytes are copied before the buffer advances, then the value is taken verbatim. A duplicate key throws, as for declared keys.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void CaptureUnknownStringKeyed(ref MessagePackUnknownMembers? members, scoped ReadOnlySpan<byte> keyUtf8)
        {
            var key = keyUtf8.ToArray();
            buffer.Advance(keyUtf8.Length);
            (members ??= new MessagePackUnknownMembers(isMap: true)).AddStringKeyed(key, buffer.ReadRaw(rejectCircularReferences: true));
        }

        /// <summary>Captures one array element beyond the declared keys into <paramref name="members"/>, creating the packet on first use.</summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void CaptureUnknownIntKeyed(ref MessagePackUnknownMembers? members, int index)
        {
            (members ??= new MessagePackUnknownMembers(isMap: false)).AddIntKeyed(index, buffer.ReadRaw(rejectCircularReferences: true));
        }

        /// <summary>
        /// Captures the array element at a key hole, an index inside the declared key range with no member, into <paramref name="members"/>, creating the packet on first use.
        /// Nil is consumed without capturing, since serialization regenerates it for every hole anyway. Anything else is held for replay at the same index.
        /// </summary>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void CaptureUnknownIntKeyedHole(ref MessagePackUnknownMembers? members, int index)
        {
            if (buffer.TryReadNil())
            {
                return;
            }
            (members ??= new MessagePackUnknownMembers(isMap: false)).AddIntKeyed(index, buffer.ReadRaw(rejectCircularReferences: true));
        }
    }
}
