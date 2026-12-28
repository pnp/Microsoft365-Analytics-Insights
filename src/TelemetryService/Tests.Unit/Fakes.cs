using UsageReporting;

namespace Tests.Unit;

/// <summary>
/// In-memory stand-ins for the Cosmos-backed telemetry store, so the services under test can be
/// exercised without Azure. Deliberately hand-rolled rather than mocked: the interfaces are tiny
/// and the fakes double as assertion helpers (SavedModels, LoadCallCount).
/// </summary>
internal sealed class FakeTelemetryStore : ITelemetrySaveAdaptor, ITelemetryQueryAdaptor
{
    private readonly List<AnonUsageStatsModel> _current = new();

    public List<AnonUsageStatsModel> SavedModels { get; } = new();
    public int LoadAllCallCount { get; private set; }
    public int? LastMaxItems { get; private set; }

    public void Seed(params AnonUsageStatsModel[] models) => _current.AddRange(models);

    public Task<(AnonUsageStatsModel? Report, string? Version)> LoadCurrentRecordByClientId(AnonUsageStatsModel model)
    {
        lock (_current)
        {
            var match = _current.FirstOrDefault(m => m.AnonClientId == model.AnonClientId);
            return Task.FromResult((match == null ? null : new AnonUsageStatsModel { AnonClientId = model.AnonClientId }.UpdateWith(match),
                match?.Generated?.Ticks.ToString()));
        }
    }

    public Task<bool> SaveOrUpdate(AnonUsageStatsModel newVersion, string? expectedVersion)
    {
        lock (_current)
        {
            var match = _current.FirstOrDefault(m => m.AnonClientId == newVersion.AnonClientId);
            if (match?.Generated?.Ticks.ToString() != expectedVersion) return Task.FromResult(false);
            if (match != null) _current.Remove(match);
            _current.Add(newVersion);
            SavedModels.Add(newVersion);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<AnonUsageStatsModel>> LoadAllCurrentAsync(int? maxItems = null)
    {
        LoadAllCallCount++;
        LastMaxItems = maxItems;
        return Task.FromResult<IReadOnlyList<AnonUsageStatsModel>>(_current.ToList());
    }
}

/// <summary>
/// In-memory <see cref="IClientAnnotationStore"/>. Annotations are the one place real customer
/// identity exists, so tests use obviously-synthetic names (Contoso) only.
/// </summary>
internal sealed class FakeClientAnnotationStore : IClientAnnotationStore
{
    private readonly Dictionary<string, ClientAnnotation> _items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Set to make every read throw, to prove the dashboard degrades rather than fails.</summary>
    public bool ThrowOnLoad { get; set; }

    public void Seed(params ClientAnnotation[] annotations)
    {
        foreach (var a in annotations) _items[a.id] = a;
    }

    public Task<IReadOnlyList<ClientAnnotation>> LoadAllAsync()
    {
        if (ThrowOnLoad) throw new InvalidOperationException("Annotation store unavailable");
        return Task.FromResult<IReadOnlyList<ClientAnnotation>>(_items.Values.ToList());
    }

    public Task<ClientAnnotation> GetAsync(string anonClientId)
    {
        _items.TryGetValue(anonClientId, out var found);
        return Task.FromResult(found!);
    }

    public Task SaveAsync(ClientAnnotation annotation)
    {
        _items[annotation.id] = annotation;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string anonClientId)
    {
        _items.Remove(anonClientId);
        return Task.CompletedTask;
    }

    public int Count => _items.Count;
}

internal static class TestData
{
    /// <summary>Builds a client report. Chain <see cref="WithTables"/> to attach table stats.</summary>
    public static AnonUsageStatsModel Client(
        string id,
        DateTime? generated = null,
        string? build = null,
        string? imports = null,
        int? aiDataPoints = null)
    {
        return new AnonUsageStatsModel
        {
            AnonClientId = id,
            Generated = generated ?? DateTime.UtcNow,
            BuildVersionLabel = build,
            ConfiguredImportsEnabledDescription = imports,
            DataPointsFromAITotal = aiDataPoints,
            TableStats = new List<AnonUsageStatsModel.TableStat>()
        };
    }

    /// <summary>Attaches table stats given as (schema, table, rows, sizeMB).</summary>
    public static AnonUsageStatsModel WithTables(
        this AnonUsageStatsModel model,
        params (string? Schema, string Table, long Rows, decimal SizeMB)[] tables)
    {
        model.TableStats = tables.Select(t => new AnonUsageStatsModel.TableStat
        {
            SchemaName = t.Schema,
            TableName = t.Table,
            Rows = t.Rows,
            TotalSpaceMB = t.SizeMB
        }).ToList();
        return model;
    }
}
