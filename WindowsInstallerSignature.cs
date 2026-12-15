#if WINDOWS
using System.Formats.Asn1;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;

namespace Skopka.Studio;

// Match the single SHA-256 Authenticode signature produced by scripts/sign-release.ps1.
// The self-signed publisher is pinned here, independently of the release download.
internal static class WindowsInstallerSignature
{
    private const string Publisher = "67D9962EFBF36DCD790420D2C64CC9FF97A7248C2E9C4D0B779C56334234D664";
    private const string Sha256 = "2.16.840.1.101.3.4.2.1";

    internal static void Verify(Stream file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var header = headers.PEHeader ?? throw new InvalidDataException();
        int checksum = headers.PEHeaderStartOffset + 64;
        int directory = headers.PEHeaderStartOffset + (header.Magic == PEMagic.PE32 ? 128 : 144);
        var table = header.CertificateTableDirectory;
        // The certificate table uses a file offset, not a virtual address.
        int offset = table.RelativeVirtualAddress;
        if (offset < directory + 8 || table.Size is < 8 or > 1024 * 1024 ||
            (long)offset + table.Size != file.Length) throw new InvalidDataException();

        file.Position = offset;
        using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadInt32() != table.Size || reader.ReadUInt16() != 0x0200 || reader.ReadUInt16() != 2)
            throw new InvalidDataException();

        var cms = new SignedCms();
        cms.Decode(reader.ReadBytes(table.Size - 8));
        if (cms.ContentInfo.ContentType.Value != "1.3.6.1.4.1.311.2.1.4" || cms.SignerInfos.Count != 1 ||
            cms.SignerInfos[0].DigestAlgorithm.Value != Sha256 ||
            cms.SignerInfos[0].Certificate?.GetCertHashString(HashAlgorithmName.SHA256) != Publisher)
            throw new CryptographicException();
        cms.CheckSignature(verifySignatureOnly: true);

        var content = new AsnReader(cms.ContentInfo.Content, AsnEncodingRules.BER).ReadSequence();
        content.ReadEncodedValue();
        var digest = content.ReadSequence();
        if (digest.ReadSequence().ReadObjectIdentifier() != Sha256) throw new CryptographicException();
        var expected = digest.ReadOctetString();

        // Authenticode excludes CheckSum, the security directory entry and the signature itself.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        Append(0, checksum);
        Append(checksum + 4, directory);
        Append(directory + 8, offset);
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), expected))
            throw new CryptographicException();

        void Append(int from, int to)
        {
            file.Position = from;
            while (file.Position < to)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, to - file.Position);
                file.ReadExactly(buffer.AsSpan(0, count));
                hash.AppendData(buffer, 0, count);
            }
        }
    }
}
#endif
