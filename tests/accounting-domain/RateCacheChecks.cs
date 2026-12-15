using System.Text.Json;
using Concealment.Accounting;

internal static class RateCacheChecks
{
    internal static void Run(Action<bool, string> check)
    {
        const string key = "observed|AirVent|hash|in|Oxygen:123";
        var observed = new OfflineRateCache.Entry(key, 1, 1, 1, 0, false);
        var recipe = observed with { Key = "Refinery|Iron", Epoch = 2 };
        var snapshot = JsonSerializer.Serialize(
            new
            {
                Entries = new[] { observed, recipe },
                Epochs = new Dictionary<string, int> { [recipe.Key] = 2 },
            }
        );
        OfflineRateCache.Restore(snapshot);
        check(
            !OfflineRateCache.TryGet(key, out _),
            "old port observations must not survive restore"
        );
        check(
            OfflineRateCache.TryGet(recipe.Key, out var saved) && saved == recipe,
            "recipe and its epoch survive restore"
        );
        var old = JsonSerializer.Serialize(
            new[] { observed, recipe with { Epoch = 1, Samples = 3 } }
        );
        OfflineRateCache.Receive(old);
        OfflineRateCache.Restore(old);
        check(
            !OfflineRateCache.PersistedRecord().Contains(key),
            "an old node or array save cannot repopulate port observations"
        );
        check(
            OfflineRateCache.TryGet(recipe.Key, out saved) && saved == recipe,
            "a stale recipe cannot replace the restored rate"
        );
    }
}
