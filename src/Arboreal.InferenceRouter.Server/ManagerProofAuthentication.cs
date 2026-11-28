using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed class ManagerProofAuthentication
{
    private const int MaximumSignatureBytes = 1024;
    private readonly X509Certificate2 _identity;
    private readonly Guid _issuerEpoch;
    private readonly DateTimeOffset _notBefore;
    private readonly DateTimeOffset _notAfter;

    private ManagerProofAuthentication(X509Certificate2 identity, Guid issuerEpoch, string keySha256)
    {
        _identity = identity;
        _issuerEpoch = issuerEpoch;
        KeySha256 = keySha256;
        _notBefore = new DateTimeOffset(identity.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        _notAfter = new DateTimeOffset(identity.NotAfter.ToUniversalTime(), TimeSpan.Zero);
    }

    internal string KeySha256 { get; }

    internal static string KeyDigest(X509Certificate2 identity) =>
        Convert.ToHexString(SHA256.HashData(identity.PublicKey.ExportSubjectPublicKeyInfo()));

    internal static ManagerProofAuthentication Open(X509Certificate2 identity, Guid issuerEpoch, string expectedKey)
    {
        if (issuerEpoch == Guid.Empty || !identity.HasPrivateKey || KeyDigest(identity) != expectedKey)
            throw Unusable();
        var signer = new ManagerProofAuthentication(identity, issuerEpoch, expectedKey);
        // A supported TLS key is not necessarily a supported proof signer. Test the
        // exact algorithm and the bounded signature round trip before enabling effects.
        var challenge = SHA256.HashData("air-manager-settlement-key-check-v1"u8);
        var signature = signer.Sign(challenge);
        if (!signer.Verify(challenge, signature)) throw Unusable();
        return signer;
    }

    // An expired enrollment cannot authorize new work. The same anchored key can
    // still attest to settlements that already exist and verify historical seals.
    internal bool AllowsNewEffect(DateTimeOffset now) => now >= _notBefore && now < _notAfter;

    internal ManagerDisposition Seal(ManagerDisposition proof)
    {
        if (!proof.Offer.RetainProofUntilAdopted || !WriterManagerUse.IsRetirementProof(proof.Offer, proof)) return proof;
        return proof with { Seal = new(_issuerEpoch, KeySha256, Convert.ToBase64String(Sign(Digest(proof, _issuerEpoch)))) };
    }

    internal bool Verifies(ManagerDisposition proof)
    {
        if (proof.Seal is not { Signature.Length: > 0 and <= 1368 } seal ||
            seal.IssuerEpoch != _issuerEpoch || seal.SignerSha256 != KeySha256 || !proof.Offer.RetainProofUntilAdopted ||
            !WriterManagerUse.IsRetirementProof(proof.Offer, proof)) return false;
        Span<byte> signature = stackalloc byte[MaximumSignatureBytes];
        if (!Convert.TryFromBase64String(seal.Signature, signature, out var length)) return false;
        return Verify(Digest(proof, _issuerEpoch), signature[..length]);
    }

    private byte[] Sign(byte[] digest)
    {
        using var ellipticKey = _identity.GetECDsaPrivateKey();
        if (ellipticKey is { KeySize: 256 or 384 or 521 }) return ellipticKey.SignHash(digest);
        using var rsaKey = _identity.GetRSAPrivateKey();
        if (rsaKey is not { KeySize: >= 2048 and <= MaximumSignatureBytes * 8 }) throw Unusable();
        var signature = rsaKey.SignHash(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return signature.Length <= MaximumSignatureBytes ? signature : throw Unusable();
    }

    private bool Verify(byte[] digest, ReadOnlySpan<byte> signature)
    {
        using var ellipticKey = _identity.GetECDsaPublicKey();
        if (ellipticKey is not null) return ellipticKey.VerifyHash(digest, signature);
        using var rsaKey = _identity.GetRSAPublicKey();
        return rsaKey?.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss) == true;
    }

    private static InvalidOperationException Unusable() => new("The commissioned adoption proof signer is unusable.");

    private static byte[] Digest(ManagerDisposition proof, Guid issuerEpoch)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(proof with { Seal = null, ProofAdopted = false },
            RemoteManagerJson.Default.ManagerDisposition);
        Span<byte> epoch = stackalloc byte[16];
        issuerEpoch.TryWriteBytes(epoch, bigEndian: true, out _);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("air-manager-settlement-v1"u8);
        digest.AppendData(epoch);
        digest.AppendData(bytes);
        return digest.GetHashAndReset();
    }
}
