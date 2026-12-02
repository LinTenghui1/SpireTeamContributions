using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;

namespace SpireTeamContributions;

internal sealed class CombatAccounting : IDisposable
{
    internal readonly CombatState State;
    internal readonly ScoreLedger Ledger;
    internal readonly StunAccounting Stuns = new();
    internal readonly CardSupport Cards = new();
    internal readonly PetSupport Pets = new();
    internal readonly Dictionary<OrbModel, List<Portion>> DarkCharge = new();
    internal static readonly Origin Unknown = new(0, new("unknown", "未归属"));
    internal enum Attribute { Strength, Dexterity, Focus }
    private readonly Dictionary<PowerModel, Stock> powers = new();
    private readonly Dictionary<Creature, EnemyTarget> monsters = new();
    private readonly Dictionary<Creature, Shield> shields = new();
    private readonly Dictionary<(Creature Holder, Attribute Kind, PowerModel? Token, Origin Source), decimal> attributeChanges = new();
    private readonly Dictionary<Player, DrawAllowance> draws = new();
    private readonly Dictionary<(CardModel, int), Portion[]> replays = new();
    private readonly Dictionary<(CardPlay, Creature), (int Hits, Portion[] Sources)> dismantleHits = new();
    private readonly Dictionary<DamageResult, HitCredit> hits = new();

    public CombatAccounting(CombatState combat, ScoreLedger ledger)
    {
        State = combat;
        Ledger = ledger;
        foreach (var p in combat.Players)
            shields[p.Creature] = new Shield(this, p);
        foreach (var creature in combat.Creatures)
            foreach (var power in creature.Powers)
                Seed(power);
    }

    public void Dispose()
    {
        foreach (var shield in shields.Values) shield.Dispose();
        Pets.Dispose();
    }

    internal EnemyTarget Enemy(Creature creature)
    {
        if (!monsters.TryGetValue(creature, out var target))
            monsters[creature] = target = new(monsters.Count + 1,
                Mod.Display(() => creature.Monster!.Title.GetFormattedText(), creature.ModelId.Entry));
        return target;
    }

    internal Origin OriginFor(PowerModel power, int slot, Creature? holder = null)
    {
        holder ??= power.Owner;
        return new(slot, Mod.PowerEffect(power), holder?.Side == CombatSide.Enemy ? Enemy(holder) : null);
    }

    private static bool EqualPeople(PowerModel p) =>
        p is WeakPower or VulnerablePower or DebilitatePower or ShrinkPower or ConquerorPower or IntangiblePower;

    private void Seed(PowerModel power)
    {
        if (powers.ContainsKey(power)) return;
        var stock = powers[power] = new();
        int slot = Mod.OwnerSlot(power.Applier);
        stock.Add(OriginFor(power, slot), Math.Abs((decimal)power.Amount));
        StatusHooks.Watch(power.GetType());
    }

    public Portion[] Sources(PowerModel power)
    {
        if (powers.TryGetValue(power, out var stock) && stock.Total > 0)
            return stock.Shares(EqualPeople(power));
        int slot = Mod.OwnerSlot(power.Applier);
        if (slot == 0) slot = Mod.OwnerSlot(power.Owner);
        return Allocation.One(OriginFor(power, slot));
    }

    public void Applied(PowerModel power, Creature target, Creature? applier, int delta)
    {
        if (delta == 0) return;
        var action = Mod.ActionInCombat();
        int player = Mod.OwnerSlot(applier);
        var causes = Allocation.One(OriginFor(power, player, target));
        bool fromAction = action is { Kind: Mod.ActionKind.Card or Mod.ActionKind.Potion }
            && (applier == null || (applier == target && action.Target == target));
        if (fromAction && delta > 0)
            causes = Allocation.One(OriginFor(power, action!.Player, target));
        if (action is { Kind: Mod.ActionKind.Potion, PotionGrant: { } item } &&
            (fromAction || player == item.Player))
            causes = Allocation.One(OriginFor(power, item.Player, target).Through(item));
        var parent = action?.Power;
        bool temporary = (parent is TemporaryStrengthPower && power is StrengthPower)
            || (parent is TemporaryDexterityPower && power is DexterityPower)
            || (parent is TemporaryFocusPower && power is FocusPower);
        bool derived = parent != null && parent != power && action!.Providers is { Length: > 0 }
            && (applier == null || applier == parent.Owner || applier == parent.Applier);
        if (temporary && player > 0 && action!.Method is "BeforeApplied" or "AfterPowerAmountChanged")
        {
            var temporarySource = OriginFor(parent!, player, target);
            if (action.PotionGrant is { } grant) temporarySource = temporarySource.Through(grant);
            causes = Allocation.One(OriginFor(power, player, target).Through(temporarySource));
        }
        else if ((derived || temporary) && action!.Providers != null)
        {
            // The damage from Oblivion -> Doom is scored once, visible under both status details.
            causes = action.Providers.Select(part => new Portion(
                OriginFor(power, part.Source.Player, target).Through(part.Source),
                part.Units)).ToArray();
        }

        // Engine decrements also pass through PowerReceived, usually with no applier.
        bool expires = applier == null && delta < 0 && !temporary;
        bool restores = temporary && action!.Method == "AfterSideTurnEnd";
        if (!expires && !restores)
        {
            foreach (var part in Allocation.Split(causes, delta))
                Ledger.Observe(OriginFor(power, part.Source.Player, target), part.Units);
        }
        if (AttributeKind(power) is { } kind)
        {
            PowerModel? token = temporary ? parent : null;
            if (restores)
            {
                foreach (var key in attributeChanges.Keys.Where(k => k.Holder == target && k.Token == token).ToArray())
                    attributeChanges.Remove(key);
            }
            else if (!expires)
            {
                foreach (var part in Allocation.Split(causes, delta).Where(p => p.Source.Player > 0))
                {
                    var key = (target, kind, token, part.Source);
                    attributeChanges[key] = attributeChanges.GetValueOrDefault(key) + part.Units;
                    if (attributeChanges[key] == 0) attributeChanges.Remove(key);
                }
            }
        }
        if (!powers.TryGetValue(power, out var stock))
            powers[power] = stock = new();
        if (delta > 0 || (power is ShrinkPower && delta < 0 && applier != null))
        {
            foreach (var part in Allocation.Split(causes, Math.Abs((decimal)delta))) stock.Add(part.Source, part.Units);
        }
        else
            stock.Consume(-delta, EqualPeople(power));
        StatusHooks.Watch(power.GetType());
    }

    public void Removed(PowerModel power)
    {
        powers.Remove(power);
        if (AttributeKind(power) is { } kind && power.Amount != 0 && power.Owner is { } owner)
            foreach (var key in attributeChanges.Keys.Where(k => k.Holder == owner && k.Kind == kind).ToArray())
                attributeChanges.Remove(key);
    }

    private static Attribute? AttributeKind(PowerModel power) => power switch
    {
        StrengthPower => Attribute.Strength,
        DexterityPower => Attribute.Dexterity,
        FocusPower => Attribute.Focus,
        _ => null
    };

    public IEnumerable<Portion> AttributeOf(Creature? creature, Attribute kind) =>
        attributeChanges.Where(kv => kv.Key.Holder == creature && kv.Key.Kind == kind)
            .GroupBy(kv => kv.Key.Source)
            .Select(g => new Portion(g.Key, g.Sum(kv => kv.Value))).Where(p => p.Units != 0);

    public void AssignBlock(Creature receiver, int amount, Portion[] providers)
    {
        if (shields.TryGetValue(receiver, out var shield)) shield.Assign(amount, providers);
    }

    internal sealed class Shield : IDisposable
    {
        private readonly CombatAccounting accounting;
        private readonly Player owner;
        private readonly Stock stock = new();
        private decimal unassignedGain;
        public Shield(CombatAccounting accounting, Player owner)
        {
            this.accounting = accounting;
            this.owner = owner;
            stock.Add(Unknown, owner.Creature.Block);
            owner.Creature.BlockChanged += Changed;
        }
        public void Dispose() => owner.Creature.BlockChanged -= Changed;
        private void Changed(int oldBlock, int newBlock) => Mod.Guard(() =>
        {
            unassignedGain = Math.Max(0, newBlock - oldBlock);
            if (unassignedGain > 0)
                stock.Add(Unknown, unassignedGain);
            else
            {
                bool used = StatusHooks.Absorbing == owner.Creature;
                stock.Consume(oldBlock - newBlock, false, part =>
                {
                    if (used) accounting.Ledger.Credit(part.Source, Resource.AllyBlock, Mod.Slot(owner), part.Units);
                });
            }
        });
        public void Assign(decimal requested, Portion[] providers)
        {
            decimal assigned = Math.Min(requested, unassignedGain);
            unassignedGain = 0;
            if (providers.Length == 0 || assigned <= 0) return;
            stock.Add(Unknown, -assigned);
            var extra = BlockAccounting.Take(owner.Creature);
            decimal bonus = extra == null ? 0 : Math.Max(0, assigned - extra.BaseBlock);
            if (extra != null)
                foreach (var part in Allocation.Split(extra.Bonus, bonus)) stock.Add(part.Source, part.Units);
            foreach (var part in Allocation.Split(extra?.EnabledBy ?? providers, assigned - bonus)) stock.Add(part.Source, part.Units);
        }
    }

    public void Award(Resource resource, int beneficiary, decimal amount, IReadOnlyList<Portion> providers,
        bool isDamageAssist = false)
    {
        foreach (var part in Allocation.Split(providers, amount))
            Ledger.Credit(part.Source, resource, beneficiary, part.Units, isDamageAssist);
    }

    public void CaptureHit(DamageResult result, HitCredit hit) => hits[result] = hit;
    public HitCredit? TakeHit(DamageResult result) => hits.Remove(result, out var hit) ? hit : null;

    public void BeginPlay(CardModel card)
    {
        foreach (var key in replays.Keys.Where(k => k.Item1 == card).ToArray()) replays.Remove(key);
        if (card is Dismantle)
            foreach (var key in dismantleHits.Keys.Where(k => k.Item1.Card == card).ToArray()) dismantleHits.Remove(key);
    }
    public void Replay(CardModel card, int start, int end, Portion[] sources)
    {
        for (int i = start; i < end; i++) replays[(card, i)] = sources;
    }
    public Portion[]? ReplayFor(CardPlay play) =>
        replays.TryGetValue((play.Card, play.PlayIndex), out var sources) ? sources : null;
    public Portion[]? CurrentReplay(CardModel card) => replays.GetValueOrDefault((card, card.CurrentPlayIndex));

    public Portion[]? DismantleBonus(CardPlay play, Creature target)
    {
        if (play.Card is not Dismantle || play.Target != target) return null;
        var key = (play, target);
        if (!dismantleHits.TryGetValue(key, out var prior))
        {
            var sources = target.GetPower<VulnerablePower>() is { } vulnerable ? Sources(vulnerable) : Array.Empty<Portion>();
            dismantleHits[key] = (1, sources);
            return null;
        }
        int hit = prior.Hits + 1;
        dismantleHits[key] = (hit, prior.Sources);
        return hit <= play.Card.DynamicVars.HitCount.IntValue ? prior.Sources : null;
    }

    public void SetDrawAllowance(Player player, decimal total, IEnumerable<Portion> extras)
    {
        var shares = extras.ToArray();
        decimal extra = shares.Sum(p => p.Units);
        int baseline = Math.Max(0, (int)(total - extra));
        if (player.PlayerCombatState?.TurnNumber == 1)
            baseline = Math.Max(baseline, MegaCrit.Sts2.Core.Entities.Cards.PileType.Draw.GetPile(player).Cards
                .Count(c => c.Keywords.Contains(CardKeyword.Innate) && c.Enchantment?.ShouldStartAtBottomOfDrawPile != true));
        draws[player] = new(baseline, Math.Min((int)total - baseline, (int)extra), shares);
    }
    private sealed record DrawAllowance(int Baseline, int Extra, Portion[] Sources) { public int Drawn; }
    public void HandDraw(Player player)
    {
        if (!draws.TryGetValue(player, out var allowance)) return;
        int number = ++allowance.Drawn;
        if (number > allowance.Baseline && number <= allowance.Baseline + allowance.Extra)
            Award(Resource.AllyDraw, Mod.Slot(player), 1, allowance.Sources);
    }
}
