using System.Buffers.Binary;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// Universal binaries, for builds with several RuntimeIdentifiers. The layout rules were checked
// byte for byte against Apple's lipo on a real arm64 + x86_64 simulator build (the executable and
// five dylibs), and a universal dylib signed here passes `codesign --verify --strict`.
public class LipoTests
{
    const uint X86_64 = 0x01000007, Arm64 = 0x0100000c;
    const uint SimulatorPlatform = 7;

    static byte[] Thin(uint cpu) => DeviceSigningTests.Executable(SimulatorPlatform, reserveSignature: true, cpuType: cpu);

    [Test]
    public async Task CreateLaysSlicesOutAsLipoDoes()
    {
        byte[] arm = Thin(Arm64), x86 = Thin(X86_64);
        // Given arm64 first, lipo still puts it last; each slice starts at its own page alignment.
        byte[] fat = Lipo.Create([Lipo.ThinSlice(arm), Lipo.ThinSlice(x86)]);

        await Assert.That(Lipo.IsFat(fat)).IsTrue();
        await Assert.That(BinaryPrimitives.ReadUInt32BigEndian(fat.AsSpan(4))).IsEqualTo(2u);
        var slices = Lipo.Slices(fat);
        await Assert.That(slices.Select(Lipo.ArchName).ToArray()).IsEquivalentTo(new[] { "x86_64", "arm64" });
        await Assert.That(slices[0].Align).IsEqualTo(12);
        await Assert.That(slices[1].Align).IsEqualTo(14);
        await Assert.That(BinaryPrimitives.ReadUInt32BigEndian(fat.AsSpan(8 + 8))).IsEqualTo(4096u);   // x86_64 offset
        uint armOffset = BinaryPrimitives.ReadUInt32BigEndian(fat.AsSpan(28 + 8));
        await Assert.That(armOffset % 16384).IsEqualTo(0u);
        await Assert.That(slices[0].Data.SequenceEqual(x86)).IsTrue();
        await Assert.That(slices[1].Data.SequenceEqual(arm)).IsTrue();
    }

    [Test]
    public async Task CreateRejectsTwoSlicesOfOneArchitecture()
    {
        await Assert.That(() => Lipo.Create([Lipo.ThinSlice(Thin(Arm64)), Lipo.ThinSlice(Thin(Arm64))])).Throws<AppleToolException>();
    }

    [Test]
    public async Task InfoPrintsWhatLipoPrints()
    {
        string dir = Directory.CreateTempSubdirectory("lipo-test-").FullName;
        string thin = Path.Combine(dir, "thin"), fat = Path.Combine(dir, "fat");
        File.WriteAllBytes(thin, Thin(Arm64));
        File.WriteAllBytes(fat, Lipo.Create([Lipo.ThinSlice(Thin(Arm64)), Lipo.ThinSlice(Thin(X86_64))]));
        var output = new StringWriter();
        await Assert.That(Lipo.Run(["-info", fat, thin], output)).IsEqualTo(0);
        await Assert.That(output.ToString()).IsEqualTo(
            $"Architectures in the fat file: {fat} are: x86_64 arm64 \nNon-fat file: {thin} is architecture: arm64\n");
    }

    [Test]
    public async Task ThinExtractsOneArchitecture()
    {
        string dir = Directory.CreateTempSubdirectory("lipo-test-").FullName;
        string fat = Path.Combine(dir, "fat"), output = Path.Combine(dir, "x86");
        byte[] x86 = Thin(X86_64);
        File.WriteAllBytes(fat, Lipo.Create([Lipo.ThinSlice(Thin(Arm64)), Lipo.ThinSlice(x86)]));
        await Assert.That(Lipo.Run(["-thin", "x86_64", fat, "-output", output], TextWriter.Null)).IsEqualTo(0);
        await Assert.That(File.ReadAllBytes(output).SequenceEqual(x86)).IsTrue();
    }

    [Test]
    public async Task SigningAUniversalFileSignsEverySlice()
    {
        byte[] fat = Lipo.Create([Lipo.ThinSlice(Thin(Arm64)), Lipo.ThinSlice(Thin(X86_64))]);
        byte[] signed = MachoSigner.Sign(fat, new SignOptions("libtest"));

        var slices = Lipo.Slices(signed);
        await Assert.That(slices.Count).IsEqualTo(2);
        foreach (var slice in slices)
        {
            // Every slice carries its own signature, and codesign's 16 KiB layout.
            var (offset, size, _) = DeviceSigningTests.Signature(slice.Data);
            await Assert.That(size).IsGreaterThan(0u);
            await Assert.That(BinaryPrimitives.ReadUInt32BigEndian(slice.Data.AsSpan((int)offset))).IsEqualTo(0xfade0cc0u);
            await Assert.That(slice.Align).IsEqualTo(14);
        }
    }
}
