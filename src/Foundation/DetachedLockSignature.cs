using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;

namespace HermesOvms.Installer;

internal static class DetachedLockSignature
{
    private const string Data = "1.2.840.113549.1.7.1", SignedData = "1.2.840.113549.1.7.2";

    internal static string Verify(byte[] payload, byte[] signature)
    {
        try
        {
            var input = new AsnReader(signature, AsnEncodingRules.DER);
            var envelope = input.ReadSequence(); input.ThrowIfNotEmpty();
            if (envelope.ReadObjectIdentifier() != SignedData) throw new CryptographicException();
            var wrapper = envelope.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)); envelope.ThrowIfNotEmpty();
            var signed = wrapper.ReadSequence(); wrapper.ThrowIfNotEmpty();
            signed.ReadInteger(); var digests = signed.ReadSetOf();
            var digest = digests.ReadSequence(); digests.ThrowIfNotEmpty();
            if (digest.ReadObjectIdentifier() != "2.16.840.1.101.3.4.2.1") throw new CryptographicException();
            if (digest.HasData) digest.ReadNull(); digest.ThrowIfNotEmpty();
            var content = signed.ReadSequence();
            if (content.ReadObjectIdentifier() != Data) throw new CryptographicException();
            content.ThrowIfNotEmpty();

            var cms = new SignedCms(new ContentInfo(payload), detached: true); cms.Decode(signature);
            if (cms.SignerInfos.Count != 1 || cms.Certificates.Count != 1) throw new CryptographicException();
            var signer = cms.SignerInfos[0];
            if (signer.DigestAlgorithm.Value != "2.16.840.1.101.3.4.2.1" || signer.SignatureAlgorithm.Value is not ("1.2.840.113549.1.1.1" or "1.2.840.113549.1.1.11") ||
                signer.UnsignedAttributes.Count != 0 || signer.Certificate is not { } certificate || !certificate.Equals(cms.Certificates[0])) throw new CryptographicException();
            using var rsa = certificate.GetRSAPublicKey();
            if (rsa == null || rsa.KeySize < 3072) throw new CryptographicException();
            signer.CheckSignature(verifySignatureOnly: true);
            return Convert.ToHexString(SHA256.HashData(rsa.ExportSubjectPublicKeyInfo()));
        }
        catch (Exception error) when (error is CryptographicException or AsnContentException or ArgumentException)
        { throw new InvalidDataException("Invalid detached CMS signature."); }
    }
}