using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireTeamContributions;

internal sealed class CardSupport
{
    private sealed record Upgrade(int Level, Origin Source, Dictionary<string, decimal> Changes);
    private sealed record BeforeUpgrade(Origin Source, Dictionary<string, decimal> Values);
    private readonly Dictionary<CardModel, List<Upgrade>> upgrades = new();
    private readonly Dictionary<CardModel, List<Portion>> forging = new();
    private readonly Dictionary<CardModel, List<Origin>> replays = new();

    internal static void Install(Harmony harmony)
    {
        HarmonyMethod Patch(string name) => new(AccessTools.Method(typeof(CardSupport), name));
        harmony.Patch(AccessTools.Method(typeof(SovereignBlade), nameof(SovereignBlade.AddDamage)),
            postfix: Patch(nameof(AfterForge)));
        harmony.Patch(AccessTools.Method(typeof(CardModel), nameof(CardModel.UpgradeInternal)),
            Patch(nameof(Upgrading)), Patch(nameof(Upgraded)));
        harmony.Patch(AccessTools.Method(typeof(CardModel), nameof(CardModel.DowngradeInternal)),
            postfix: Patch(nameof(Downgraded)));
        harmony.Patch(AccessTools.PropertySetter(typeof(CardModel), nameof(CardModel.BaseReplayCount)),
            Patch(nameof(BeforeReplay)), Patch(nameof(AfterReplay)));
        harmony.Patch(AccessTools.Method(typeof(Hook), nameof(Hook.ModifyCardPlayCount)),
            Patch(nameof(InsertReplays)));
        harmony.Patch(AccessTools.Method(typeof(CombatState), nameof(CombatState.CloneCard)),
            postfix: Patch(nameof(Cloned)));
    }

    private static Origin? PotionFor(CardModel card, string id)
    {
        var potion = Mod.AllyPotionFor(card.Owner, id);
        return potion == null ? null : new Origin(potion.Player, Mod.Card(card)!).Through(potion);
    }

    private static void AfterForge(SovereignBlade __instance, decimal amount) => Mod.Guard(() =>
    {
        if (amount <= 0 || Mod.Accounting is not { } account ||
            PotionFor(__instance, "potion:KINGS_COURAGE") is not { } source) return;
        if (!account.Cards.forging.TryGetValue(__instance, out var changes))
            account.Cards.forging[__instance] = changes = new();
        changes.Add(new(source, amount));
    });

    private static Dictionary<string, decimal> Values(CardModel card) => card.DynamicVars
        .Where(pair => pair.Value is DamageVar or BlockVar)
        .ToDictionary(pair => pair.Key, pair => pair.Value.BaseValue);

    private static void Upgrading(CardModel __instance, out BeforeUpgrade? __state)
    {
        BeforeUpgrade? before = null;
        Mod.Guard(() =>
        {
            if (__instance.IsMutable && __instance.Pile?.Type == PileType.Hand &&
                PotionFor(__instance, "potion:BLESSING_OF_THE_FORGE") is { } source)
                before = new(source, Values(__instance));
        });
        __state = before;
    }

    private static void Upgraded(CardModel __instance, BeforeUpgrade? __state) => Mod.Guard(() =>
    {
        if (__state == null || Mod.Accounting is not { } account) return;
        var changes = Values(__instance).Where(pair => __state.Values.TryGetValue(pair.Key, out decimal old) && pair.Value > old)
            .ToDictionary(pair => pair.Key, pair => pair.Value - __state.Values[pair.Key]);
        if (changes.Count == 0) return;
        if (!account.Cards.upgrades.TryGetValue(__instance, out var history))
            account.Cards.upgrades[__instance] = history = new();
        history.Add(new(__instance.CurrentUpgradeLevel, __state.Source, changes));
    });

    private static void Downgraded(CardModel __instance) => Mod.Guard(() =>
    {
        if (Mod.Accounting?.Cards.upgrades.TryGetValue(__instance, out var history) == true)
            history.RemoveAll(entry => entry.Level > __instance.CurrentUpgradeLevel);
    });

    private static void BeforeReplay(CardModel __instance, out int __state) => __state = __instance.BaseReplayCount;

    private static void AfterReplay(CardModel __instance, int __state) => Mod.Guard(() =>
    {
        if (Mod.Accounting is not { } account || !__instance.IsMutable) return;
        int delta = __instance.BaseReplayCount - __state;
        if (delta > 0 && __instance.Tags.Contains(CardTag.Strike) &&
            PotionFor(__instance, "potion:SOLDIERS_STEW") is { } source)
        {
            if (!account.Cards.replays.TryGetValue(__instance, out var entries))
                account.Cards.replays[__instance] = entries = new();
            for (int i = 0; i < delta; i++) entries.Add(source);
        }
        else if (delta < 0 && account.Cards.replays.TryGetValue(__instance, out var entries))
        {
            int removed = Math.Min(entries.Count, -delta);
            entries.RemoveRange(entries.Count - removed, removed);
        }
    });

    private static void InsertReplays(ICombatState combatState, CardModel card, int playCount) => Mod.Guard(() =>
    {
        if (Mod.Accounting is not { } account || account.State != combatState ||
            !account.Cards.replays.TryGetValue(card, out var entries) || entries.Count == 0) return;
        int count = card.BaseReplayCount + card.ExtraReplayThisTurn - entries.Count;
        int start = (card.Enchantment?.EnchantPlayCount(count) ?? count) + 1;
        foreach (var source in entries)
        {
            count++;
            int end = Math.Min(playCount, (card.Enchantment?.EnchantPlayCount(count) ?? count) + 1);
            account.Replay(card, start, end, Allocation.One(source));
            start = end;
        }
    });

    private static void Cloned(CombatState __instance, CardModel mutableCard, CardModel __result) => Mod.Guard(() =>
    {
        if (Mod.Accounting is not { } account || account.State != __instance) return;
        var cards = account.Cards;
        if (cards.upgrades.TryGetValue(mutableCard, out var upgraded)) cards.upgrades[__result] = new(upgraded);
        if (cards.forging.TryGetValue(mutableCard, out var forged)) cards.forging[__result] = new(forged);
        if (cards.replays.TryGetValue(mutableCard, out var replayed)) cards.replays[__result] = new(replayed);
    });

    internal Portion[] Damage(CardModel card, decimal value, ValueProp props)
    {
        var raised = Changes<DamageVar>(card, value, props);
        return card is SovereignBlade && value == card.DynamicVars.Damage.BaseValue &&
            forging.TryGetValue(card, out var forge) ? raised.Concat(forge).ToArray() : raised;
    }

    internal Portion[] Block(CardModel card, decimal value, ValueProp props) => Changes<BlockVar>(card, value, props);

    private Portion[] Changes<T>(CardModel card, decimal value, ValueProp props) where T : DynamicVar
    {
        if (!upgrades.TryGetValue(card, out var history)) return Array.Empty<Portion>();
        // A numeric upgrade is attributable only when the committed command uses that card value.
        var matches = card.DynamicVars
            .Where(pair => pair.Value is T && pair.Value.BaseValue == value && Props(pair.Value) == props)
            .Select(pair => pair.Key).Take(2).ToArray();
        if (matches.Length != 1) return Array.Empty<Portion>();
        return history.Where(h => h.Changes.ContainsKey(matches[0]))
            .Select(h => new Portion(h.Source, h.Changes[matches[0]])).ToArray();
    }

    private static ValueProp Props(DynamicVar value) => value switch
    {
        DamageVar damage => damage.Props,
        BlockVar block => block.Props,
        _ => default
    };
}
