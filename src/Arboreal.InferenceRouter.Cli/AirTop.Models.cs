using System.Globalization;
using System.Text;
using Arboreal.InferenceRouter.Monitoring;

namespace Arboreal.InferenceRouter.Cli;

internal sealed partial class AirTop
{
    private static readonly string[] ModelHeaders = ["Model", "Engine", "Context × lanes"];
    private MonitorCatalog? _lastCatalog;
    private TopTable _models = new(ModelHeaders, []);

    private void RefreshModels(MonitorCatalog? catalog)
    {
        if (ReferenceEquals(_lastCatalog, catalog)) return;
        _lastCatalog = catalog;
        var rows = catalog is null ? [] : catalog.Engines.SelectMany(engine =>
                engine.Models.Select(model => (engine.Name, Model: model)))
            .OrderBy(static row => row.Model.Id, StringComparer.Ordinal)
            .ThenBy(static row => row.Name, StringComparer.Ordinal)
            .Select(row => ModelRow(catalog, row.Name, row.Model)).ToArray();
        _models = new TopTable(ModelHeaders, rows).ReuseIfUnchanged(_models);
    }

    private static string ModelsMessage(MonitorSnapshot state)
    {
        const string empty = "No configured model placements.";
        if (state.CatalogError is { } error)
            return state.Catalog is null ? $"Catalog unavailable ({error})." : $"Stale catalog ({error}).\n{empty}";
        return state.Catalog is null ? "Reading catalog…" : empty;
    }

    private static TopRow ModelRow(MonitorCatalog catalog, string engine, MonitorCatalogModel model)
    {
        var profiles = model.Profiles.OrderBy(static profile => profile.MaxContext)
            .ThenBy(static profile => profile.MaxSlots).ThenBy(static profile => profile.Name, StringComparer.Ordinal).ToArray();
        var summary = profiles.Length == 0
            ? model.ConfiguredContextWindow is { } window && window > 0 ? $"{CompactContext(window)} × ?" : "No profiles"
            : string.Join(" · ", profiles.GroupBy(static profile => profile.MaxContext).Select(static group =>
                $"{CompactContext(group.Key)} × {string.Join("/", group.Select(static profile => profile.MaxSlots).Distinct().Select(static lanes => lanes.ToString(CultureInfo.InvariantCulture)))}"));

        var detail = new StringBuilder().Append("Model ").Append(FullModelText(model.Id))
            .Append("\nEngine ").Append(FullModelText(engine));
        if (profiles.Length == 0)
        {
            detail.Append("\nNo profiles.");
            if (model.ConfiguredContextWindow is > 0)
                detail.Append(CultureInfo.InvariantCulture, $"\nConfigured context {model.ConfiguredContextWindow:N0} tokens. Lanes unreported.");
        }
        else
        {
            detail.Append("\nCatalog profiles · context tokens × lanes");
            foreach (var profile in profiles)
            {
                detail.Append(CultureInfo.InvariantCulture, $"\n{FullModelText(profile.Name)}  {profile.MaxContext:N0} × {profile.MaxSlots}");
                if (profile.Name == model.DefaultProfile) detail.Append(" (default)");
            }
        }
        if (model.DefaultProfile is { } configured && !profiles.Any(profile => profile.Name == configured))
            detail.Append("\nDefault profile ").Append(FullModelText(configured));
        if (model.Aliases.Length > 0)
            detail.Append("\nAliases ").AppendJoin(", ", model.Aliases.Select(FullModelText));
        if (catalog.DefaultModel == model.Id || model.Aliases.Contains(catalog.DefaultModel, StringComparer.OrdinalIgnoreCase))
            detail.Append("\nDefault model ").Append(FullModelText(catalog.DefaultModel));
        detail.Append(CultureInfo.InvariantCulture, $"\nCatalog {FullModelText(catalog.Instance)} · generation {catalog.Generation}");

        var key = FormattableString.Invariant($"{model.Id.Length}:{model.Id}{engine}");
        return new(key, "Model", Text(model.Id), detail.ToString(),
            Cells: [FullModelText(model.Id), FullModelText(engine), summary]);
    }

    private static string CompactContext(long context) => context == 1_048_576 ? "1M" :
        context % 1024 == 0 ? FormattableString.Invariant($"{context / 1024}k") :
        context.ToString("N0", CultureInfo.InvariantCulture);

    private static string FullModelText(string value) => Text(value, value.Length);
}
