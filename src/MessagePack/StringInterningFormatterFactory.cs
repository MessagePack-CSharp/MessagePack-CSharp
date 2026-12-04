using MessagePack.Formatters;

namespace MessagePack;

/// <summary>
/// Opt-in by chain composition, before the default chain:
/// <c>new MessagePackFormatterResolver([new StringInterningFormatterFactory(), MessagePackFormatterFactory.Default])</c>.
/// The factory owns the intern pool: its instance is the pool's sharing scope (put the same factory into several
/// resolvers to share one pool) and its lifetime, and <see cref="Clear"/> empties it. The pool holds strong references
/// and grows for every distinct string it ever sees, so use it where the value space is known to be small
/// (column names, enum-like tags) or clear it at the boundaries you choose.
/// </summary>
public sealed partial class StringInterningFormatterFactory : MessagePackFormatterFactory
{
    // one pool shared by every buffer-pair instantiation, so all entry points (bytes / stream / sequence) intern into the same pool.
    readonly StringInternPool pool = new();

    /// <summary>
    /// Empties the pool. Safe to call at any time, including while other threads deserialize: strings already handed
    /// out stay valid, and a string read afterwards gets a new instance, shared from then on.
    /// </summary>
    public void Clear()
    {
        pool.Clear();
    }

    // one method, two signatures: net9+ overrides the base virtual (constraints
    // inherited); downlevel has no base member, so the constraints are spelled out
#if NET9_0_OR_GREATER
    public override object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
#else
    public object? CreateFormatter<TWriteBuffer, TReadBuffer>(Type type)
        where TWriteBuffer : struct, IWriteBuffer
        where TReadBuffer : struct, IReadBuffer
#endif
    {
        if (type == typeof(string))
        {
            return new StringInterningFormatter<TWriteBuffer, TReadBuffer>(pool);
        }

        return null;
    }
}
