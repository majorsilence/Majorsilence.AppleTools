using System.Buffers.Binary;
using Majorsilence.AppleTools;

namespace Majorsilence.AppleTools.Tests;

// Ad-hoc signatures laid out byte for byte as Apple's codesign does. The three rules below were
// found by signing the same files with both (12 thin and 3 universal executables and dylibs, and
// a simulator app bundle), which then came out identical.
public class AdhocSigningTests
{
    const uint SimulatorPlatform = 7;

    static uint SuperBlobLength(byte[] signed, uint offset) => BinaryPrimitives.ReadUInt32BigEndian(signed.AsSpan((int)offset + 4));

    [Test]
    public async Task AFileThatIsNotCodeIsToldApart()
    {
        // The workload signs a bundle's Metal libraries one by one (Google Maps' GMSShaders.metallib);
        // codesign leaves what isn't Mach-O to its bundle's resource seal.
        await Assert.That(MachoSigner.IsMachO([.. "MTLB"u8, 1, 0, 2, 0])).IsFalse();
        await Assert.That(MachoSigner.IsMachO(DeviceSigningTests.Executable(SimulatorPlatform, reserveSignature: true))).IsTrue();
        await Assert.That(MachoSigner.IsMachO([0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 2])).IsTrue();
    }

    [Test]
    public async Task TheSignatureAreaIsTheSignaturePlus8RoundedTo16()
    {
        byte[] signed = MachoSigner.Sign(DeviceSigningTests.Executable(SimulatorPlatform, reserveSignature: true), new SignOptions("libtest"));
        var (offset, size, _) = DeviceSigningTests.Signature(signed);
        uint length = SuperBlobLength(signed, offset);
        await Assert.That(size).IsEqualTo((length + 8 + 15) / 16 * 16);
        await Assert.That((uint)signed.Length).IsEqualTo(offset + size);
    }

    [Test]
    public async Task ResigningKeepsThePreviousBytesBeyondTheNewSignature()
    {
        // Signed once with a certificate-sized reservation, then again ad hoc: codesign writes the
        // new, smaller signature over the old one and leaves the rest of its area as it was.
        byte[] first = DeviceSigningTests.Executable(SimulatorPlatform, reserveSignature: true);
        var (offset, _, _) = DeviceSigningTests.Signature(first);
        var withOld = new byte[offset + 4096];
        first.AsSpan(0, (int)offset).CopyTo(withOld);
        for (int i = (int)offset; i < withOld.Length; i++)
            withOld[i] = (byte)(i * 7 + 1);
        // Point LC_CODE_SIGNATURE and __LINKEDIT at the old 4 KiB signature area.
        int ncmds = (int)BinaryPrimitives.ReadUInt32LittleEndian(withOld.AsSpan(16)), off = 32;
        for (int i = 0; i < ncmds; i++)
        {
            uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(withOld.AsSpan(off));
            if (cmd == 0x1d)
                BinaryPrimitives.WriteUInt32LittleEndian(withOld.AsSpan(off + 12), 4096);
            if (cmd == 0x19 && System.Text.Encoding.ASCII.GetString(withOld, off + 8, 10) == "__LINKEDIT")
            {
                ulong fileOff = BinaryPrimitives.ReadUInt64LittleEndian(withOld.AsSpan(off + 40));
                BinaryPrimitives.WriteUInt64LittleEndian(withOld.AsSpan(off + 48), (ulong)withOld.Length - fileOff);
            }
            off += (int)BinaryPrimitives.ReadUInt32LittleEndian(withOld.AsSpan(off + 4));
        }

        byte[] signed = MachoSigner.Sign(withOld, new SignOptions("libtest"));
        var (sigOffset, size, _) = DeviceSigningTests.Signature(signed);
        uint length = SuperBlobLength(signed, sigOffset);
        await Assert.That(sigOffset).IsEqualTo(offset);
        await Assert.That(size).IsLessThan(4096u);
        await Assert.That(signed.AsSpan((int)(sigOffset + length), (int)(size - length)).SequenceEqual(withOld.AsSpan((int)(sigOffset + length), (int)(size - length)))).IsTrue();
    }

    [Test]
    public async Task ALoneExecutableIsIdentifiedByNameAndUuid()
    {
        byte[] exe = DeviceSigningTests.Executable(SimulatorPlatform, reserveSignature: true);
        await Assert.That(MachoSigner.DefaultIdentifier("/x/tool", exe)).IsEqualTo("tool");   // no LC_UUID

        byte[] withUuid = AddUuid(exe, Convert.FromHexString("4A4F7E310CB13DE9BAE52F95A5DEF119"));
        await Assert.That(MachoSigner.DefaultIdentifier("/x/IBTest", withUuid)).IsEqualTo("IBTest-555549444a4f7e310cb13de9bae52f95a5def119");

        // A dylib keeps its plain name (Apple's codesign: no UUID suffix).
        byte[] dylib = (byte[])withUuid.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(dylib.AsSpan(12), 6);
        await Assert.That(MachoSigner.DefaultIdentifier("/x/libfoo.dylib", dylib)).IsEqualTo("libfoo");
    }

    // Adds an LC_UUID in the header padding (the test executables leave room after their commands).
    static byte[] AddUuid(byte[] d, byte[] uuid)
    {
        var copy = (byte[])d.Clone();
        uint ncmds = BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(16));
        uint sizeofcmds = BinaryPrimitives.ReadUInt32LittleEndian(copy.AsSpan(20));
        int at = 32 + (int)sizeofcmds;
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(at), 0x1b);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(at + 4), 24);
        uuid.CopyTo(copy, at + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(16), ncmds + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(20), sizeofcmds + 24);
        return copy;
    }
}
