using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Arboreal.InferenceRouter.Server;

public static partial class ServerApp
{
    internal sealed record BackgroundConfiguration(RouterConfig Config, ReloadConfiguration? Reload,
        string? ReloadToken, AdmissionConcurrency Concurrency, byte[] Fingerprint)
    {
        internal static BackgroundConfiguration Read(string path)
        {
            var source = File.ReadAllText(path);
            var credential = Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_RELOAD_TOKEN");
            var reload = string.IsNullOrWhiteSpace(credential) ? null : RouterConfigLoader.LoadForReload(source, path);
            reload?.ValidateNames();
            var config = reload?.Config ?? RouterConfigLoader.Load(source, path,
                isJson: Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase));
            if (config.OwnedPrivatePolicy || config.CommercialProviders.Values.Any(static provider => provider.Enabled))
                throw new RouterConfigException("The configuration requires a protected serving role.");
            foreach (var engine in config.Engines.Values) EngineRuntime.ValidateOrdinaryStartup(engine);
            var concurrency = AdmissionConcurrency.Open(Environment.GetEnvironmentVariable("ARBOREAL_ROUTER_CONCURRENCY_FILE") ??
                path + ".concurrency.json");
            return new(config, reload, credential, concurrency, SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        }

        internal void ValidateListener(string? urls)
        {
            string[] addresses = string.IsNullOrWhiteSpace(urls) ? [Config.Listen]
                : urls.Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (var item in addresses)
            {
                var address = BindingAddress.Parse(item);
                if (!address.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                    !address.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
                    address.PathBase.Length != 0 || address.Port is < 0 or > 65535)
                    throw new RouterConfigException("The configured listener is invalid.");
            }
        }
    }

    private static Task WriteServiceDrainingAsync(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "1";
        return WriteErrorAsync(context, 503, RouterCore.ServiceDrainingCode, RouterCore.ServiceDrainingMessage);
    }
}
