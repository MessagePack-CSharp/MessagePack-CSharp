using MessagePack;
using MessagePack.Tests.Trimmed.GeneratedTypes;

namespace MessagePack.Tests.Trimmed;

// TrimGeneratedBox<T> and TrimGeneratedPair<,> are generated in MessagePack.Tests.Trimmed.GeneratedTypes, which never
// saw TrimColor: the instantiations below exist only at run time, so the generated tier has to close the formatter
// definition the generator registered. The chain has no reflection tier, which would otherwise answer with the same
// bytes and hide a failure.
public class TrimmedGeneratedOpenGenericTests
{
    [Fact]
    public void OneTypeParameter()
    {
        var bytes = Trimmed.Serialize(new TrimGeneratedBox<TrimColor> { Value = TrimColor.Green }, Chains.WithoutReflection);
        Assert.Equal(new byte[] { 0x91, 0x01 }, bytes);
        Assert.Equal(TrimColor.Green, Trimmed.Deserialize<TrimGeneratedBox<TrimColor>>(bytes, Chains.WithoutReflection).Value);
    }

    [Fact]
    public void TwoTypeParameters()
    {
        var bytes = Trimmed.Serialize(new TrimGeneratedPair<TrimColor, string> { First = TrimColor.Green, Second = "a" }, Chains.WithoutReflection);
        Assert.Equal(new byte[] { 0x92, 0x01, 0xa1, 0x61 }, bytes);
        var back = Trimmed.Deserialize<TrimGeneratedPair<TrimColor, string>>(bytes, Chains.WithoutReflection);
        Assert.Equal(TrimColor.Green, back.First);
        Assert.Equal("a", back.Second);
    }
}
