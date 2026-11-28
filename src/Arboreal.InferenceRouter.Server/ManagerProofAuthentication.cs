using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal static class ManagerProofAuthentication
{
    internal static ManagerDisposition Seal(ManagerDisposition proof, Guid issuerEpoch, X509Certificate2 identity)
    {
        if (issuerEpoch == Guid.Empty || !proof.Offer.RetainProofUntilAdopted ||
            !WriterManagerUse.IsRetirementProof(proof.Offer, proof)) return proof;
        var digest = Digest(proof, issuerEpoch);
        using var ellipticKey = identity.GetECDsaPrivateKey();
        if (ellipticKey is not null) return WithSeal(ellipticKey.SignHash(digest));
        using var rsaKey = identity.GetRSAPrivateKey();
        return rsaKey is null ? proof : WithSeal(rsaKey.SignHash(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));

        ManagerDisposition WithSeal(byte[] signature) => proof with
        {
            Seal = new(issuerEpoch, Convert.ToBase64String(signature)),
        };
    }

    internal static bool Verifies(ManagerDisposition proof, Guid issuerEpoch, X509Certificate2 identity)
    {
        if (issuerEpoch == Guid.Empty || proof.Seal is not { Signature.Length: > 0 and <= 1400 } seal ||
            seal.IssuerEpoch != issuerEpoch || !proof.Offer.RetainProofUntilAdopted ||
            !WriterManagerUse.IsRetirementProof(proof.Offer, proof)) return false;
        Span<byte> signature = stackalloc byte[1050];
        if (!Convert.TryFromBase64String(seal.Signature, signature, out var length)) return false;
        var digest = Digest(proof, issuerEpoch);
        using var ellipticKey = identity.GetECDsaPublicKey();
        if (ellipticKey is not null) return ellipticKey.VerifyHash(digest, signature[..length]);
        using var rsaKey = identity.GetRSAPublicKey();
        return rsaKey?.VerifyHash(digest, signature[..length], HashAlgorithmName.SHA256, RSASignaturePadding.Pss) == true;
    }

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
