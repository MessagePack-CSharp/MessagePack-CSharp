using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace MessagePack;

// The intern pool behind StringInterningFormatterFactory: a table from the UTF-8 bytes of a str payload to the one
// string instance handed out for them. Keying by the wire bytes means a hit never materializes a string (nor a char
// buffer to look one up by), on every target: the netstandard builds have no span lookup into the BCL collections.
// The concurrency design is TypeKeyHashTable's, for the same usage shape: Get is called per string read and Add settles
// down once the value space has been seen, so Get is lock-free and only Add takes a lock. Open addressing over a
// power-of-two array kept at most half full, entries never change once published, and there is no Remove; Clear swaps
// in a fresh array, so a reader still probing the old one finishes on a consistent snapshot.
// The keys come from the payload, so the hash is the library's keyed SipHash: with a predictable hash, chosen keys
// would pile onto one probe run.
// A key is the bytes as they arrived. Well-formed UTF-8 encodes each string exactly one way, so equal strings share
// one entry; malformed sequences that decode to equal strings (through U+FFFD) are distinct keys and get distinct
// instances, each still stable for its own bytes.
sealed class StringInternPool
{
    struct Entry
    {
        public byte[]? Utf8; // null marks an empty slot
        public string? Value;
        public int Hash;
    }

    const int InitialSize = 16;
    const int MaxSize = 1 << 30;

    Entry[] entries = new Entry[InitialSize];
    int count;
    readonly object writerLock = new();

    internal int Count => Volatile.Read(ref count);

    /// <summary>Returns the pooled string for these UTF-8 bytes, decoding and adding it on the first sight.</summary>
    public string Intern(ReadOnlySpan<byte> utf8)
    {
        var hash = GetHash(utf8);

        // no Volatile.Read on the array reference, as in TypeKeyHashTable.TryGetValue: the writer publishes a new
        // array with a release write, and the reads that depend on a freshly loaded reference are ordered after that load
        if (TryGet(entries, utf8, hash, out var value))
        {
            return value;
        }
        return Add(utf8, hash);
    }

    public void Clear()
    {
        lock (writerLock)
        {
            // a fresh array rather than wiping the live one: lock-free readers may be probing it, and dropping it
            // returns the memory a spike grew the table to
            count = 0;
            Volatile.Write(ref entries, new Entry[InitialSize]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int GetHash(ReadOnlySpan<byte> utf8)
    {
        var h = SipHash.Hash64(utf8, HashFloodingResistantEqualityComparer.sipHashKey0, HashFloodingResistantEqualityComparer.sipHashKey1);
        return (int)(h ^ (h >> 32)); // fold, don't truncate
    }

    static bool TryGet(Entry[] table, ReadOnlySpan<byte> utf8, int hash, [NotNullWhen(true)] out string? value)
    {
        var mask = table.Length - 1;
        for (var i = hash & mask; ; i = (i + 1) & mask)
        {
            // the key is read first, with an acquire read: an add writes Value and Hash into a free slot of the live
            // array and release-writes the key last, so a reader that sees the key sees a complete entry
            ref var slot = ref table[i];
            var key = Volatile.Read(ref slot.Utf8);
            if (key is null)
            {
                value = null;
                return false;
            }
            if (slot.Hash == hash && utf8.SequenceEqual(key))
            {
                value = slot.Value!;
                return true;
            }
        }
    }

    string Add(ReadOnlySpan<byte> utf8, int hash)
    {
        // decoded and copied before the lock, which then covers only the probe and the publish; a thread that loses
        // the race to add the same bytes drops its copy and returns the winner's
        var value = Encoding.UTF8.GetString(utf8);
        var key = utf8.ToArray();

        lock (writerLock)
        {
            var current = entries;
            if (TryGet(current, utf8, hash, out var existing))
            {
                return existing;
            }

            if ((count + 1) * 2L > current.Length) // Load factor > 0.5, grow
            {
                if (current.Length >= MaxSize)
                {
                    return value; // the table cannot grow any further: served, but not pooled
                }

                var next = new Entry[current.Length * 2];
                foreach (var entry in current)
                {
                    if (entry.Utf8 is not null)
                    {
                        Insert(next, entry.Utf8, entry.Value!, entry.Hash);
                    }
                }
                Insert(next, key, value, hash);
                count++;
                Volatile.Write(ref entries, next);
            }
            else
            {
                // into a free slot of the live array: the half-full rule keeps an empty slot in every probe run, so
                // other keys' lookups still terminate
                Insert(current, key, value, hash);
                count++;
            }
            return value;
        }
    }

    static void Insert(Entry[] table, byte[] key, string value, int hash)
    {
        var mask = table.Length - 1;
        for (var i = hash & mask; ; i = (i + 1) & mask)
        {
            ref var slot = ref table[i];
            if (slot.Utf8 is null)
            {
                slot.Value = value;
                slot.Hash = hash;
                Volatile.Write(ref slot.Utf8, key);
                return;
            }
        }
    }
}
