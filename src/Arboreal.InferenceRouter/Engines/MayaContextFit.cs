using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Lifecycle;

namespace Arboreal.InferenceRouter;

internal static class MayaContextFit
{
    internal const string Renderer = "deepseek-text-v1";
    internal const string NativeRenderer = "deepseek-native-v1";
    internal const string NativeFormat = "maya-deepseek-fit-v1";
    internal const string NativeHeader = "X-Maya-Request-Fit";
    internal const int MaximumReplyBytes = 128 * 1024;

    internal static int ValidateBody(InferenceRequest request)
    {
        if (request.IsLegacyCompletionHttp || request.Tuning is not null) throw Invalid();
        return ReadOutputLimit(request.Body);
    }

    internal static int ReadNativeOutputLimit(InferenceRequest request)
    {
        if (request.IsLegacyCompletionHttp || request.Tuning is not null) throw InvalidNative();
        try
        {
            using var json = JsonDocument.Parse(request.Body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0)
                throw InvalidNative();
            var tokens = root.TryGetProperty("max_tokens", out var max);
            var completions = root.TryGetProperty("max_completion_tokens", out var completion);
            var limit = tokens ? max : completion;
            if (tokens == completions || limit.ValueKind != JsonValueKind.Number ||
                !limit.TryGetInt32(out var output) || output <= 0 ||
                root.TryGetProperty("n", out var choices) &&
                (choices.ValueKind != JsonValueKind.Number || !choices.TryGetInt32(out var n) || n != 1))
                throw InvalidNative();
            return output;
        }
        catch (JsonException) { throw InvalidNative(); }
    }

    internal static int ReadOutputLimit(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var messages) ||
                messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0 ||
                !messages.EnumerateArray().All(IsTextMessage) || !root.EnumerateObject().All(IsSupportedMember) ||
                !ProvesStableRender(root, messages)) throw Invalid();

            var tokens = root.TryGetProperty("max_tokens", out var max);
            var completions = root.TryGetProperty("max_completion_tokens", out var completion);
            var limit = tokens ? max : completion;
            if (tokens == completions || limit.ValueKind != JsonValueKind.Number ||
                !limit.TryGetInt32(out var output) || output <= 0) throw Invalid();
            return output;
        }
        catch (JsonException) { throw Invalid(); }
    }

    // This enrollment covers Maya's DeepSeek text renderer. Its loop guard cannot
    // rewrite history without assistant output or tool results. Held thinking off
    // also excludes the generation-only thinking-resume prompts.
    private static bool ProvesStableRender(JsonElement root, JsonElement messages)
    {
        if (root.TryGetProperty("tool_choice", out var choice) &&
            (choice.ValueKind != JsonValueKind.String || choice.GetString() is not ("auto" or "none"))) return false;
        if (messages.EnumerateArray().Any(static message => message.GetProperty("role").ValueEquals("assistant")))
            return false;
        if (root.TryGetProperty("reasoning_effort", out var effort) && !ReadValue(root, "reasoning_effort", "none"))
            return false;
        if (!root.TryGetProperty("chat_template_kwargs", out var template)) return effort.ValueKind == JsonValueKind.String;
        return template.TryGetProperty("enable_thinking", out var enabled) && enabled.ValueKind == JsonValueKind.False;
    }

    private static bool IsTextMessage(JsonElement message) => message.ValueKind == JsonValueKind.Object &&
        message.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String &&
        role.GetString() is "system" or "developer" or "user" or "assistant" &&
        message.TryGetProperty("content", out var content) && IsTextContent(content) &&
        message.EnumerateObject().All(static property => property.Name is "role" or "content");

    private static bool IsTextContent(JsonElement content) => content.ValueKind == JsonValueKind.String ||
        content.ValueKind == JsonValueKind.Array && content.EnumerateArray().All(static part =>
            ReadValue(part, "type", "text") && part.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String &&
            part.EnumerateObject().All(static field => field.Name is "type" or "text"));

    private static bool IsSupportedMember(JsonProperty member) => member.Name switch
    {
        "n" => member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt32(out var n) && n == 1,
        "chat_template_kwargs" => member.Value.ValueKind == JsonValueKind.Object && member.Value.EnumerateObject().All(static argument =>
            argument.Name == "enable_thinking" && argument.Value.ValueKind == JsonValueKind.False ||
            argument.Name == "preserve_thinking" && argument.Value.ValueKind is JsonValueKind.True or JsonValueKind.False),
        "tools" => member.Value.ValueKind == JsonValueKind.Array && member.Value.EnumerateArray().All(static tool =>
            ReadValue(tool, "type", "function") && tool.TryGetProperty("function", out var function) &&
            function.ValueKind == JsonValueKind.Object && function.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String),
        "model" or "messages" or "tool_choice" or "stream" or "stream_options" or "max_tokens" or "max_completion_tokens" or
        "temperature" or "top_p" or "top_k" or "min_p" or "seed" or "stop" or "frequency_penalty" or "presence_penalty" or
        "reasoning_effort" or "return_progress" or "timings_per_token" => true,
        _ => false,
    };

    internal static bool IsQualifiedProbe(HttpRequestMessage request, EngineDefinition engine) => engine.MayaContextFit is not null &&
        (request.Method == HttpMethod.Get && request.Content is null &&
            (request.RequestUri == EngineRuntime.Combine(engine.Endpoint, "/v1/models") ||
             request.RequestUri == EngineRuntime.Combine(engine.Endpoint, "/props") || request.RequestUri == EngineRuntime.Combine(engine.Endpoint, "/health")) ||
         request.Method == HttpMethod.Post && request.Content is ReadOnlyMemoryContent &&
            request.RequestUri == EngineRuntime.Combine(engine.Endpoint,
                engine.MayaContextFit.Renderer == NativeRenderer ? "/api/request-fit" : "/api/tokens"));

    internal static bool ReadNumber(JsonElement root, string name, out long value)
    {
        value = 0;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var member) &&
            member.ValueKind == JsonValueKind.Number && member.TryGetInt64(out value);
    }

    internal static bool ReadValue(JsonElement root, string name, string value) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var member) &&
        member.ValueKind == JsonValueKind.String && member.ValueEquals(value);

    internal static RouterRequestException Invalid() =>
        new("invalid_context", "numeric context requires a supported text prompt, thinking off and one positive output limit");

    internal static RouterRequestException InvalidNative() =>
        new("invalid_context", "automatic context fit requires a supported Maya DeepSeek text chat with one choice and one positive output limit");

    internal static RouterRequestException Unavailable() => new("context_fit_unavailable", "no current qualified Maya context count is available");
}

internal sealed record MayaFitEvidence(EngineCapability Capability, long Required, long Window, int Lanes, int AdmissionTarget,
    string? NativePlan = null);

public sealed partial class EngineRuntime
{
    // Leave one of Maya's preparation permits available for checked generation.
    // As with the switch gate, waits are cancelled by the router rather than
    // disposing this semaphore while a physical exchange might still release it.
    private readonly SemaphoreSlim _mayaPlanGate = new(1, 1);
    internal bool HasMayaPlan => _mayaPlanGate.CurrentCount == 0;
    internal bool TryEnterMayaPlan() => _mayaPlanGate.Wait(0);
    internal Task EnterMayaPlanAsync(CancellationToken ct) => _mayaPlanGate.WaitAsync(ct);
    internal void ExitMayaPlan() => _mayaPlanGate.Release();

    internal async Task<MayaFitEvidence> ProveMayaFitAsync(string model, long floor, ReadOnlyMemory<byte> body,
        OwnedTicketPolicy? owned, LocalLifecycleGroup.Lease? lease, Action requireTime, CancellationToken ct,
        AutomaticMayaFit? automatic = null, EngineCapability? expected = null)
    {
        if (ResponseTimeout is null || _def.MayaContextFit is not { } enrollment || model != enrollment.Model ||
            enrollment.Renderer != (automatic is null ? MayaContextFit.Renderer : MayaContextFit.NativeRenderer))
            throw MayaContextFit.Unavailable();
        var output = automatic?.Output ?? MayaContextFit.ReadOutputLimit(body);
        var capability = Capability;
        if (expected is not null && !ReferenceEquals(expected, capability)) throw MayaContextFit.Unavailable();
        var window = capability.Serving.WindowFor(model);
        var lanes = capability.Serving.TotalSlots;
        var fit = new MayaFitEvidence(capability, automatic is null ? floor : 0, window, lanes, EffectiveSlotLimit(capability));
        try
        {
            if (!HasCurrentMayaFit(model, fit, lease)) throw MayaContextFit.Unavailable();
            requireTime();
            await VerifyMayaNativeResidentAsync(capability.NativeWatch, ct).ConfigureAwait(false);
            await CheckRosterAsync().ConfigureAwait(false);
            await CheckServingAsync().ConfigureAwait(false);
            using var count = await QueryAsync(automatic is null ? "/api/tokens" : "/api/request-fit", body).ConfigureAwait(false);
            var result = count.RootElement;
            if (automatic is not null)
            {
                var native = ReadNativeFit(result, automatic, fit with { Required = floor }, enrollment);
                await RecheckResidentAsync().ConfigureAwait(false);
                return native;
            }
            if (!MayaContextFit.ReadNumber(result, "tokens", out var tokens) || tokens <= 0 ||
                !MayaContextFit.ReadNumber(result, "images", out var images) || images != 0 ||
                !MayaContextFit.ReadNumber(result, "max_context", out var available) || available != window ||
                !result.TryGetProperty("approximate", out var approximate) || approximate.ValueKind != JsonValueKind.False)
                throw MayaContextFit.Unavailable();

            await RecheckResidentAsync().ConfigureAwait(false);
            if (tokens > long.MaxValue - output - enrollment.ContextReserve)
                throw MayaContextFit.Invalid();
            var required = Math.Max(floor, tokens + output + enrollment.ContextReserve);
            if (required > window)
                throw new RouterRequestException("context_does_not_fit", FormattableString.Invariant(
                    $"The request requires {required} tokens and the qualified resident has {window}."));
            return fit with { Required = required };
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw MayaContextFit.Unavailable();
        }

        async Task RecheckResidentAsync()
        {
            await CheckRosterAsync().ConfigureAwait(false);
            await CheckServingAsync().ConfigureAwait(false);
            requireTime();
            await VerifyMayaNativeResidentAsync(capability.NativeWatch, ct).ConfigureAwait(false);
            if (!HasCurrentMayaFit(model, fit, lease)) throw MayaContextFit.Unavailable();
        }

        async Task CheckRosterAsync()
        {
            using var models = await QueryAsync("/v1/models").ConfigureAwait(false);
            var roster = models.RootElement;
            if (roster.ValueKind != JsonValueKind.Object || !roster.TryGetProperty("data", out var rows) ||
                rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != 1 ||
                !MayaContextFit.ReadValue(rows[0], "id", model) || !rows[0].TryGetProperty("status", out var status) ||
                !MayaContextFit.ReadValue(status, "value", "loaded") || !rows[0].TryGetProperty("meta", out var meta) ||
                !MayaContextFit.ReadNumber(meta, "n_ctx", out var modelWindow) || modelWindow != window)
                throw MayaContextFit.Unavailable();
        }

        async Task CheckServingAsync()
        {
            using var health = await QueryAsync("/health").ConfigureAwait(false);
            if (!MayaContextFit.ReadValue(health.RootElement, "model", model) ||
                !MayaContextFit.ReadValue(health.RootElement, "status", "ok") ||
                !MayaContextFit.ReadValue(health.RootElement, "version", enrollment.Version) ||
                !MayaContextFit.ReadNumber(health.RootElement, "max_context", out var healthyWindow) || healthyWindow != window)
                throw MayaContextFit.Unavailable();

            using var props = await QueryAsync("/props").ConfigureAwait(false);
            var state = props.RootElement;
            if (!MayaContextFit.ReadValue(state, "model_alias", model) ||
                !state.TryGetProperty("default_generation_settings", out var defaults) ||
                !MayaContextFit.ReadNumber(defaults, "n_ctx", out var context) || context != window ||
                !MayaContextFit.ReadNumber(state, "total_slots", out var slots) || slots != lanes ||
                !state.TryGetProperty("chat_template", out var template) || template.ValueKind != JsonValueKind.String ||
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(template.GetString()!))) != enrollment.TemplateSha256)
                throw MayaContextFit.Unavailable();
        }

        async Task<JsonDocument> QueryAsync(string path, ReadOnlyMemory<byte> payload = default)
        {
            if (!HasCurrentMayaFit(model, fit, lease)) throw MayaContextFit.Unavailable();
            if (_mayaOwnedPolicy is { } policy && (owned is null || !policy.AllowsMayaFit(owned, Name)))
                throw MayaContextFit.Unavailable();
            using var request = new HttpRequestMessage(payload.IsEmpty ? HttpMethod.Get : HttpMethod.Post, Combine(_def.Endpoint, path));
            if (!payload.IsEmpty)
            {
                request.Content = new ReadOnlyMemoryContent(payload);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            if (_apiKey is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            if (!MayaContextFit.IsQualifiedProbe(request, _def)) throw MayaContextFit.Unavailable();
            // Rendering shares the owning request's response budget. The small identity
            // reads use the engine's configured health-probe limit as well.
            using var discovery = payload.IsEmpty ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            discovery?.CancelAfter(_def.Health?.TimeoutMs ?? 5000);
            var token = discovery?.Token ?? ct;
            requireTime();
            using var response = await MayaFitHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var canDescribeNativeRefusal = automatic is not null && !payload.IsEmpty &&
                response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.RequestEntityTooLarge;
            if ((!response.IsSuccessStatusCode && !canDescribeNativeRefusal) || response.Content.Headers.ContentType?.MediaType != "application/json" ||
                response.Content.Headers.ContentLength > MayaContextFit.MaximumReplyBytes)
                throw MayaContextFit.Unavailable();
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var bytes = new MemoryStream();
            var buffer = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                if (bytes.Length + read > MayaContextFit.MaximumReplyBytes) throw MayaContextFit.Unavailable();
                bytes.Write(buffer, 0, read);
            }
            var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            if (!canDescribeNativeRefusal) return document;
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) &&
                    error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) &&
                    code.ValueKind == JsonValueKind.String)
                {
                    if (code.GetString() is "invalid_request_fit" or "request_fit_shape_limit" or "request_fit_body_limit" or "request_fit_work_limit")
                        throw MayaContextFit.InvalidNative();
                    if (code.ValueEquals("request_fit_bound_exceeded"))
                        throw new RouterRequestException("context_does_not_fit", "The native continuation exceeds the qualified context range.");
                }
                throw MayaContextFit.Unavailable();
            }
        }
    }

    private static MayaFitEvidence ReadNativeFit(JsonElement result, AutomaticMayaFit request, MayaFitEvidence resident,
        MayaContextFitDefinition enrollment)
    {
        if (!MayaContextFit.ReadValue(result, "format", MayaContextFit.NativeFormat) ||
            !MayaContextFit.ReadValue(result, "model", enrollment.Model) ||
            !MayaContextFit.ReadValue(result, "request_sha256", request.Digest) ||
            !MayaContextFit.ReadValue(result, "template_sha256", enrollment.TemplateSha256.ToLowerInvariant()) ||
            !MayaContextFit.ReadNumber(result, "input_tokens", out var input) || input is <= 0 or > int.MaxValue ||
            !MayaContextFit.ReadNumber(result, "output_tokens", out var output) || output != request.Output ||
            !MayaContextFit.ReadNumber(result, "hidden_growth", out var growth) || growth is < 0 or > int.MaxValue ||
            !MayaContextFit.ReadNumber(result, "native_slack", out var slack) || slack != 8 ||
            !MayaContextFit.ReadNumber(result, "required_context", out var required) || required > int.MaxValue ||
            required != input + output + growth + slack ||
            !MayaContextFit.ReadNumber(result, "max_context", out var window) || window != resident.Window || window > int.MaxValue ||
            !result.TryGetProperty("fits", out var fits) || fits.ValueKind != (required <= window ? JsonValueKind.True : JsonValueKind.False) ||
            !result.TryGetProperty("plan", out var token) || token.ValueKind != JsonValueKind.String ||
            token.GetString() is not { Length: 64 } plan || plan.Any(static c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw MayaContextFit.Unavailable();
        return resident with { Required = Math.Max(resident.Required, required), NativePlan = plan };
    }

    internal bool HasCurrentMayaFit(string model, MayaFitEvidence fit, LocalLifecycleGroup.Lease? lease) =>
        ReferenceEquals(Capability, fit.Capability) && fit.Required <= fit.Window && IsMayaFitResident(model, fit.Capability) &&
        (_def.ResolveLifecycleOwner() != EngineLifecycleOwner.Router || lease?.HoldsResident(this, model) == true);

    internal bool IsMayaFitResident(string model, EngineCapability capability) =>
        capability.Serving.TotalSlots > 0 && capability.Serving.WindowFor(model) > 0 &&
        ReadyIn(capability, model, capability.Serving.WindowFor(model)) && (_def.ResolveLifecycleOwner() != EngineLifecycleOwner.Router ||
            capability.NativeWatch is
                { Health: NativeLaunchHealth.Eligible, Baseline: not null } watch && watch.Launch.Model == model &&
            watch.Launch.ImageId == _def.Docker?.ImageIdentity?.Id &&
            // A verified adopted resident also publishes a watch, but it never contributes a timed fresh-launch sample.
            capability.SwitchProof is { } proof && proof.Attempt == watch.Attempt &&
            watch.Launch.Matches(proof.Target));

    private async Task VerifyMayaNativeResidentAsync(NativeLaunchWatch? watch, CancellationToken ct)
    {
        if (_def.ResolveLifecycleOwner() != EngineLifecycleOwner.Router) return;
        if (watch is not { Baseline: { } baseline } || _lifecycle?.NativeProvider is not { } native) throw MayaContextFit.Unavailable();
        using var deadline = ReadinessDeadline.Start(_clock, native.ObservationTimeout, ct);
        var observed = await native.ObserveContainerAsync(watch.Launch, deadline).ConfigureAwait(false);
        if (observed.Outcome != ReadinessStepOutcome.Completed ||
            observed.Observation is not { Status: NativeContainerStatus.Running } state || state.Stamp != baseline)
            throw MayaContextFit.Unavailable();
    }
}
