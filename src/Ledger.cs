using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireTeamContributions;

internal sealed record PlayerSlot(int Slot, string Name, string Character);
internal sealed record Effect(string Id, string Name);
internal enum Metric
{
    EnemyHpDamage, EnemyBlockDamage, EnemyFinishingHits, HpLost, PetHpLost, BlockAbsorbed,
    SelfBlock, AllyBlockGiven, AllyBlockReceived, UnknownBlockReceived,
    HealingReceived, AllyHealingByAction, AllyEnergyByAction, AllyDrawByAction,
    AllyBuffApplied, EnemyDebuffApplied, SelfBuffApplied, AllyCardsGenerated,
    CardResolved, PotionUsed, UnknownEnemyHpDamage, AllyHpLostToPotion
}
internal sealed record PotionSupply(int Provider, int Recipient, Effect Source, Effect Potion, int Floor, int? Battle);

internal sealed record Contribution(Metric Metric, int Player, int Other, Effect Effect, decimal Amount, int Events);

internal sealed class Battle(int number, int floor, string encounter, Weights weights, PlayerSlot[] players)
{
    public int Number { get; } = number;
    public int Floor { get; } = floor;
    public string Encounter { get; } = encounter;
    public string Status { get; set; } = "进行中";
    public int Rounds { get; set; }
    public ScoreLedger Scoring { get; } = new(weights, players);
    public List<Contribution> Contributions { get; } = new();
    private readonly Dictionary<(Metric, int, int, string), int> indices = new();

    public void Add(Metric metric, int player, decimal amount, Effect effect, int other = 0)
    {
        if (amount <= 0)
            return;
        var key = (metric, player, other, effect.Id);
        if (indices.TryGetValue(key, out int index))
        {
            var old = Contributions[index];
            Contributions[index] = old with { Amount = old.Amount + amount, Events = old.Events + 1 };
            return;
        }
        indices.Add(key, Contributions.Count);
        Contributions.Add(new(metric, player, other, effect, amount, 1));
    }
}

internal sealed record SessionReport(string ModVersion, DateTimeOffset StartedAt, PlayerSlot[] Players, Weights Weights)
{
    public List<Battle> Battles { get; } = new();
    public ScoreLedger BetweenBattles { get; } = new(Weights, Players);
    public List<PotionSupply> PotionsSupplied { get; } = new();
    public IEnumerable<PlayerScore> Totals => Players.Select(p => new PlayerScore(p.Slot,
        Score.From(Battles.SelectMany(b => b.Scoring.Entries).Concat(BetweenBattles.Entries)
            .Where(e => e.Source.Player == p.Slot), Weights)));
    public string Scope { get; } = "本次进入联机冒险后观察到的战斗与战斗外支援";
}
