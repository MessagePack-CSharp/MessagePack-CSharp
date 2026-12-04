using MessagePack;

namespace MessagePack.Tests.Trimmed.GeneratedTypes;

[MessagePackObject]
public class TrimGeneratedBox<T>
{
    [Key(0)] public T? Value { get; set; }
}

[MessagePackObject]
public class TrimGeneratedPair<TFirst, TSecond>
{
    [Key(0)] public TFirst? First { get; set; }
    [Key(1)] public TSecond? Second { get; set; }
}
