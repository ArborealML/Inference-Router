using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arboreal.InferenceRouter.Lifecycle;
using Microsoft.Win32.SafeHandles;

namespace Arboreal.InferenceRouter.Cli;

internal sealed record TuneWriterEnrollment(int Version, Uri Writer, string LeafSha256, string BearerProof)
{
    internal bool IsValid() => Version == 1 && Writer is { Scheme: "https", AbsolutePath: "/", Query.Length: 0 } &&
        VerifiedDispatchEnvelope.IsHttpEndpoint(Writer) && OperationHeadProtocol.IsCanonicalDigest(LeafSha256) &&
        BearerProof is { Length: 43 } && BearerProof.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(TuneWriterEnrollment))]
internal sealed partial class TuneWriterEnrollmentJson : JsonSerializerContext;

internal sealed class AirTuneWriterAdmission : ITuneAdmission, IDisposable
{
    private readonly HttpClient _client;
    private readonly string _authorization;

    private AirTuneWriterAdmission(TuneWriterEnrollment enrollment)
    {
        _client = CreatePinnedClient(enrollment.Writer, enrollment.LeafSha256);
        _authorization = "Bearer " + enrollment.BearerProof;
    }

    internal static HttpClient CreatePinnedClient(Uri origin, string leafSha256)
    {
        static bool MatchesEnrolledLeaf(X509Certificate? certificate, SslPolicyErrors errors, string digest) =>
            certificate is X509Certificate2 leaf &&
            (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) == SslPolicyErrors.None &&
            DateTime.UtcNow >= leaf.NotBefore.ToUniversalTime() && DateTime.UtcNow < leaf.NotAfter.ToUniversalTime() &&
            leaf.GetCertHashString(HashAlgorithmName.SHA256) == digest;

#pragma warning disable CA2000 // The directly constructed HttpClient owns this handler.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = AirTuneSingleModel.WitnessTime,
            SslOptions = new() { RemoteCertificateValidationCallback = (_, leaf, _, errors) =>
                MatchesEnrolledLeaf(leaf, errors, leafSha256) },
        };
#pragma warning restore CA2000
        try { return new HttpClient(handler, disposeHandler: true) { BaseAddress = origin, Timeout = Timeout.InfiniteTimeSpan }; }
        catch
        {
            handler.Dispose();
            throw;
        }
    }

    internal static AirTuneWriterAdmission? Open(SafeFileHandle proc, string enrollmentPath)
    {
        if (AirTuneFile.Read(proc, enrollmentPath) is not { Length: > 0 and <= RemoteManagerProtocol.MaximumMetadata } bytes)
            return null;
        try
        {
            return JsonSerializer.Deserialize(bytes, TuneWriterEnrollmentJson.Default.TuneWriterEnrollment) is { } enrollment &&
                enrollment.IsValid() ? new(enrollment) : null;
        }
        catch (JsonException) { return null; }
    }

    public async ValueTask<ITuneResident?> AcquireAsync(EngineDefinition engine, string model, string profile,
        string expectedRecipeSha256, CancellationToken cancellationToken)
    {
        var operation = Guid.CreateVersion7();
        var request = new WriterTuningRequest(WriterTuningAction.Acquire, operation, engine.Name, model, profile,
            expectedRecipeSha256.ToUpperInvariant(), Guid.NewGuid());
        if (!request.IsValid()) return null;
        var reply = await ExchangeAsync(request, default, cancellationToken).ConfigureAwait(false);
        if (reply.Outcome != TuningBrokerOutcome.Held) return null;
        var maximum = reply.MaximumBodyBytes is > 0 and <= RemoteManagerProtocol.MaximumBody
            ? reply.MaximumBodyBytes.Value : 0;
        return new Resident(this, request, maximum);
    }

    private async Task<ManagerTuningReply> ExchangeAsync(WriterTuningRequest request, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        using var response = await SendAsync(request, body, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var reply = await BoundedJsonFrame.ReadAsync(stream, TuningTransportJson.Default.ManagerTuningReply,
            RemoteManagerProtocol.MaximumMetadata, ct).ConfigureAwait(false);
        if (await stream.ReadAsync(new byte[1], ct).ConfigureAwait(false) != 0 || !Enum.IsDefined(reply.Outcome))
            throw new IOException("The protected tuning endpoint returned invalid evidence.");
        return reply;
    }

    private async Task<HttpResponseMessage> SendAsync(WriterTuningRequest metadata, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (body.Length != metadata.BodyLength || !metadata.IsValid()) throw new InvalidDataException("Invalid tuning command.");
        using var frame = new MemoryStream();
        await BoundedJsonFrame.WriteAsync(frame, metadata, TuningTransportJson.Default.WriterTuningRequest,
            RemoteManagerProtocol.MaximumMetadata, ct).ConfigureAwait(false);
        frame.Write(body.Span);
        using var request = new HttpRequestMessage(HttpMethod.Post, WriterTuningRequest.Path)
        {
            Content = new ReadOnlyMemoryContent(frame.GetBuffer().AsMemory(0, checked((int)frame.Length))),
        };
        request.Content.Headers.ContentType = new("application/octet-stream");
        request.Headers.Add("Authorization", _authorization);
        return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();

    private sealed class Resident(AirTuneWriterAdmission writer, WriterTuningRequest lease, int maximumBodyBytes) : ITuneResident
    {
        public int MaximumBodyBytes => maximumBodyBytes;

        public async ValueTask<TuneWitness?> ObserveAsync(Guid challenge, Guid? request, CancellationToken cancellationToken)
        {
            var reply = await writer.ExchangeAsync(lease with { Action = WriterTuningAction.Observe, Challenge = challenge, Original = request },
                default, cancellationToken).ConfigureAwait(false);
            if (reply is not { Outcome: TuningBrokerOutcome.Held, Observation: { } witness } || witness.Lease != lease.Lease ||
                witness.Idle.Challenge != challenge || witness.Target is not { } target || witness.Hardware is not { } hardware)
                return null;

            var retired = request is not null && reply.Original is { Phase: TuningOriginalPhase.Retired } original &&
                request == original.Request;
            TuneNativeSample? sample = null;
            bool? renderMatch = null;
            if (retired && witness.Measurement is { } native && native.Binds(reply.Original!))
            {
                renderMatch = native.RenderedTokensSha256 == reply.Original!.Count.RenderedTokensSha256;
                sample = new(native.Request, native.Admitted, true, native.Attempts, native.Errors, native.PromptTokens,
                    native.OutputAllowance, native.ReusedTokens, native.ServedOutputTokens, native.DecodeWorkTokens,
                    native.PrefillMicroseconds, native.DecodeMicroseconds, renderMatch);
            }
            var instance = witness.Idle.ExclusionSha256[..32].ToLowerInvariant();
            return new(challenge, instance, witness.Idle.RouteIncarnation, true, witness.Idle.Active, witness.Idle.Queued,
                witness.ContextReserve, witness.ExactSettings, target, hardware, sample, PhysicalRetiredRequest: retired ? request : null);
        }

        public async Task<int> CountAsync(byte[] body, CancellationToken cancellationToken)
        {
            var reply = await writer.ExchangeAsync(lease with { Action = WriterTuningAction.Count, Challenge = Guid.NewGuid(),
                BodyLength = body.Length }, body, cancellationToken).ConfigureAwait(false);
            if (reply.Outcome != TuningBrokerOutcome.Held)
                throw new TuneCountDispositionException(reply.Outcome, reply.RefusalStage);
            return reply.Count is { } count && count.IsValid() &&
                count.BodySha256 == TuningBrokerProtocol.Digest(body) ? count.PromptTokens : 0;
        }

        public Task<HttpResponseMessage> StartAsync(Guid request, byte[] body, CancellationToken cancellationToken) =>
            writer.SendAsync(lease with { Action = WriterTuningAction.Start, Challenge = Guid.Empty, Original = request,
                BodyLength = body.Length }, body, cancellationToken);

        public async Task<bool> ReleaseAsync(CancellationToken cancellationToken)
        {
            var reply = await writer.ExchangeAsync(lease with { Action = WriterTuningAction.Release, Challenge = Guid.NewGuid() },
                default, cancellationToken).ConfigureAwait(false);
            return reply.Outcome == TuningBrokerOutcome.Released;
        }
    }
}

internal sealed class TuneCountDispositionException(TuningBrokerOutcome outcome, TuningRefusalStage? refusalStage) : IOException
{
    internal TuningBrokerOutcome Outcome { get; } = outcome;
    internal string? RefusalStage { get; } = refusalStage is { } stage && Enum.IsDefined(stage)
        ? JsonNamingPolicy.SnakeCaseLower.ConvertName(stage.ToString()) : null;
}
