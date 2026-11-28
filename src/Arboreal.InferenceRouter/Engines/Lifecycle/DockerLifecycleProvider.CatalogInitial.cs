using System.Net.Http.Headers;

namespace Arboreal.InferenceRouter.Lifecycle;

public sealed partial class DockerLifecycleProvider
{
    internal static async ValueTask SubmitCatalogInitialAsync(SupervisedLaunchCommand command, string path,
        ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        using var handler = CreateDaemonHandler(command.SocketPath);
        using var client = CreateDaemonClient(new Uri("http://docker.engine/"), handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(OperationHeadProtocol.Timeout);
        if (!body.IsEmpty)
        {
            request.Content = new ReadOnlyMemoryContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        try
        {
            // Only the independently durable ingress receipt can authorize progression.
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (OperationHeadTransport.IsUnavailable(error) || error is HttpRequestException)
        {
            ct.ThrowIfCancellationRequested();
        }
    }
}
