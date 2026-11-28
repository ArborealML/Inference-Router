using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter.Server;

internal sealed class ManagerWriterGate(ManagerServingSettings settings, X509Certificate2 verifier,
    ServingBrokerLedger ledger, bool mayInstall = true)
{
    private readonly Lock _gate = new();
    private ManagerWriterGrant? _installed = ledger.ReadManagerGrant(settings.Authority);
    private bool _installing;

    internal static bool Matches(ManagerDelegationAuthority authority, X509Certificate2 certificate)
    {
        using var key = certificate.GetECDsaPublicKey();
        return key is { KeySize: 256 } && ManagerProofAuthentication.KeyDigest(certificate) == authority.SigningKeySha256;
    }

    internal ManagerWriterIncarnation? Current
    {
        get { lock (_gate) return CurrentUnderGate(); }
    }

    internal bool Allows(ManagerOffer offer) => Current is { } current && current == offer.Authorization?.Writer &&
        offer.Deadline > DateTimeOffset.UtcNow;

    internal T? TryAuthorize<T>(ManagerOffer offer, Func<T?> authorize) where T : class
    {
        lock (_gate) return CurrentUnderGate() is { } current && current == offer.Authorization?.Writer &&
            offer.Deadline > DateTimeOffset.UtcNow ? authorize() : null;
    }

    // Start only the immediate socket operation under the local grant gate. Any
    // asynchronous wait resumes after the lock has been released.
    internal ValueTask StartTuningEffect(ManagerWriterIncarnation? writer, Func<ValueTask> start)
    {
        lock (_gate)
            return CurrentUnderGate() is { } current && current == writer ? start() :
                ValueTask.FromException(new ServingEffectFencedException());
    }

    private ManagerWriterIncarnation? CurrentUnderGate() => !_installing && _installed is { } installed &&
        installed.IsCurrent(DateTimeOffset.UtcNow) ? installed.Incarnation : null;

    internal ManagerWriterGrant? Install(SignedManagerWriterGrant signed)
    {
        if (!mayInstall || signed.Grant is not { } grant || !grant.IsValid() || grant.Authority != settings.Authority ||
            grant.Incarnation.CommercialDomain != settings.Delegation?.CommercialDomain || grant.RouterLeafSha256 != settings.RouterLeafSha256 ||
            !grant.IsCurrent(DateTimeOffset.UtcNow) || !Verifies(signed)) return null;
        lock (_gate)
        {
            if (_installing) return null;
            if (_installed == grant) return grant;
            if (_installed is { } previous && !grant.Advances(previous)) return null;
            _installing = true;
        }

        ManagerWriterGrant? confirmed = null;
        try
        {
            if (ledger.InstallManagerGrant(grant, DateTimeOffset.UtcNow)) confirmed = grant;
            return confirmed;
        }
        finally
        {
            // A lost durable readback may have advanced the grant. Pause both writers until
            // an exact signed retry can read back the committed state.
            lock (_gate)
            {
                _installed = confirmed;
                _installing = false;
            }
        }
    }

    private bool Verifies(SignedManagerWriterGrant signed)
    {
        if (signed.Signature is not { Length: 88 }) return false;
        Span<byte> signature = stackalloc byte[64];
        if (!Convert.TryFromBase64String(signed.Signature, signature, out var count) || count != signature.Length) return false;
        using var key = verifier.GetECDsaPublicKey();
        return key?.VerifyHash(Digest(signed.Grant), signature) == true;
    }

    internal static byte[] Digest(ManagerWriterGrant grant)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("air-managed-commercial-writer-grant-v1"u8);
        digest.AppendData(JsonSerializer.SerializeToUtf8Bytes(grant, RemoteManagerJson.Default.ManagerWriterGrant));
        return digest.GetHashAndReset();
    }
}
