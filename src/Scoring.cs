using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;

namespace SpireTeamContributions;

internal enum Resource { Damage, AllyBlock, AllyHealing, AllyEnergy, AllyDraw }
internal sealed record EnemyTarget(int Number, string Name);
internal sealed record Origin(int Player, Effect Effect, EnemyTarget? Enemy = null, Origin? Trigger = null)
{
    private bool Same(Origin other) => Player == other.Player && Effect.Id == other.Effect.Id && Enemy == other.Enemy;
    internal string DisplayName()
    {
        for (var s = Trigger; s != null; s = s.Trigger)
            if (s.Effect.Id.StartsWith("potion:", StringComparison.Ordinal)) return $"{Effect.Name}（{s.Effect.Name}）";
        return Effect.Name;
    }
    internal bool Includes(Origin wanted)
    {
        for (Origin? s = this; s != null; s = s.Trigger)
            if (s.Same(wanted)) return true;
        return false;
    }
    internal Origin Through(Origin parent)
    {
        // Avoid growing a recursive chain when two effects refresh one another.
        for (Origin? s = parent; s != null; s = s.Trigger)
            if (Same(s)) return s;
        return this with { Trigger = parent };
    }
}
internal sealed record Portion(Origin Source, decimal Units);
internal sealed record ResourceEntry(Origin Source, Resource Resource, int Beneficiary, decimal Amount, bool IsDamageAssist);
internal sealed record StatusApplication(Origin Source, decimal Added, decimal Removed, int Applications);
internal sealed record StatusResult(StatusApplication Application, Score Components);

internal sealed record Weights(decimal Healing = 1.2m)
{
    public decimal Damage => 1m;
    public decimal Block => 6m / 5m;
    public decimal Energy => 6m / 2m;
    public decimal Draw => Energy;

    public static Weights Load()
    {
        var defaults = new Weights();
        try
        {
            var folder = Path.Combine(OS.GetUserDataDir(), "spire-team-contributions");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "scoring.json");
            if (!File.Exists(path))
            {
                File.WriteAllText(path, "{\n  \"Healing\": 1.2\n}\n");
                return defaults;
            }
            var settings = JsonSerializer.Deserialize<Weights>(File.ReadAllText(path));
            if (settings is { Healing: >= 0 and <= 1000 })
                return settings;
            GD.PushWarning("[SpireTeamContributions] Healing must be between 0 and 1000; using 1.2.");
        }
        catch (Exception error)
        {
            GD.PushWarning("[SpireTeamContributions] Scoring settings: " + error.Message);
        }
        return defaults;
    }
}

internal sealed record Score(decimal Damage, decimal AllyBlock, decimal AllyHealing, decimal AllyEnergy,
    decimal AllyDraw, decimal Total)
{
    public decimal DamageAssists { get; init; }
    public decimal DirectDamage => Damage - DamageAssists;
    public static Score From(IEnumerable<ResourceEntry> entries, Weights weights)
    {
        var sums = new decimal[5];
        decimal assists = 0;
        foreach (var entry in entries)
        {
            sums[(int)entry.Resource] += entry.Amount;
            if (entry.IsDamageAssist) assists += entry.Amount;
        }
        return new(sums[0], sums[1], sums[2], sums[3], sums[4],
            sums[0] + weights.Block * sums[1] + weights.Healing * sums[2] +
            weights.Energy * sums[3] + weights.Draw * sums[4]) { DamageAssists = assists };
    }
}

internal sealed record PlayerScore(int Player, Score Components);

internal sealed class ScoreLedger(Weights weights, PlayerSlot[] players)
{
    private readonly Dictionary<(Origin, Resource, int, bool), ResourceEntry> entries = new();
    private readonly Dictionary<Origin, StatusApplication> statuses = new();
    public IEnumerable<ResourceEntry> Entries => entries.Values;
    public IEnumerable<PlayerScore> Players => players.Select(p => new PlayerScore(p.Slot,
        Score.From(Entries.Where(e => e.Source.Player == p.Slot), weights)));
    public IEnumerable<StatusResult> EnemyStatuses => statuses.Values.Select(s => new StatusResult(s,
        Score.From(Entries.Where(e => e.Source.Includes(s.Source)), weights)));

    public void Observe(Origin source, decimal delta)
    {
        if (source.Enemy == null || source.Player <= 0 || delta == 0)
            return;
        statuses.TryGetValue(source, out var prior);
        statuses[source] = new(source, (prior?.Added ?? 0) + Math.Max(0, delta),
            (prior?.Removed ?? 0) + Math.Max(0, -delta), (prior?.Applications ?? 0) + 1);
    }

    public void Credit(Origin source, Resource resource, int beneficiary, decimal amount, bool isDamageAssist = false)
    {
        if (isDamageAssist && beneficiary > 0 && beneficiary == source.Player && source.Enemy == null) return;
        if (amount == 0 || (resource != Resource.Damage && (source.Player == 0 ||
            beneficiary == 0 || source.Player == beneficiary)))
            return;
        var key = (source, resource, beneficiary, isDamageAssist);
        entries.TryGetValue(key, out var previous);
        entries[key] = new(source, resource, beneficiary, (previous?.Amount ?? 0) + amount, isDamageAssist);
    }
}

internal static class Allocation
{
    public static Portion[] One(Origin origin) => new[] { new Portion(origin, 1m) };

    // Keep the exact total even when a share is a repeating decimal.
    public static IEnumerable<Portion> Split(IReadOnlyList<Portion> weights, decimal amount)
    {
        decimal units = weights.Sum(item => item.Units);
        if (units <= 0 || amount == 0)
            yield break;
        decimal rest = amount;
        for (int i = 0; i < weights.Count; i++)
        {
            decimal share = i == weights.Count - 1 ? rest : amount * weights[i].Units / units;
            rest -= share;
            yield return new(weights[i].Source, share);
        }
    }
}

internal sealed class Stock
{
    private readonly Dictionary<Origin, decimal> quantities = new();
    public decimal Total => quantities.Values.Sum();

    public void Add(Origin source, decimal amount)
    {
        decimal updated = quantities.GetValueOrDefault(source) + amount;
        if (updated <= 0)
            quantities.Remove(source);
        else
            quantities[source] = updated;
    }

    public Portion[] Shares(bool equalPeople = false)
    {
        var portions = quantities.Select(kv => new Portion(kv.Key, kv.Value)).ToArray();
        if (!equalPeople)
            return portions;
        // Each living share owner gets one vote, even after repeat applications.
        return portions.GroupBy(item => item.Source.Player)
            .SelectMany(owner => Allocation.Split(owner.ToArray(), 1)).Where(p => p.Units > 0).ToArray();
    }

    public void Consume(decimal amount, bool equalPeople, Action<Portion>? apply = null)
    {
        decimal left = Math.Min(amount, Total);
        while (left > 0 && quantities.Count != 0)
        {
            var shares = Shares(equalPeople);
            decimal weight = shares.Sum(p => p.Units);
            // A one-turn contribution can expire while another player's stacks remain.
            decimal batch = equalPeople ? Math.Min(left, shares.Min(p => quantities[p.Source] * weight / p.Units)) : left;
            if (batch <= 0) break;
            foreach (var portion in Allocation.Split(shares, batch))
            {
                decimal used = Math.Min(quantities[portion.Source], portion.Units);
                Add(portion.Source, -used);
                apply?.Invoke(new(portion.Source, used));
            }
            if (left - batch == left) break;
            left -= batch;
        }
    }
}
