using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Orbs;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireTeamContributions;

internal static class OrbAccounting
{
    internal sealed class Activation(CombatAccounting battle, OrbModel orb, bool evoke)
    {
        internal readonly CombatAccounting Battle = battle;
        internal readonly OrbModel Orb = orb;
        internal readonly Mod.ActionSource? Action = Mod.ActionInCombat();
        internal readonly decimal BeforeCharge = !evoke && orb is DarkOrb ? orb.EvokeVal : 0;
        internal readonly Origin? EnabledBy = evoke ? Mod.AllyPotionFor(orb.Owner, "potion:ESSENCE_OF_DARKNESS") : null;
        internal readonly Dictionary<decimal, Portion[]> Values = new();

        internal Portion[] Bonus(decimal amount)
        {
            if (Orb is DarkOrb && Battle.DarkCharge.TryGetValue(Orb, out var charge))
                return charge.ToArray();
            return Values.GetValueOrDefault(amount) ?? Array.Empty<Portion>();
        }
    }

    private static readonly AsyncLocal<Activation?> current = new();

    internal static void Install(Harmony harmony)
    {
        HarmonyMethod Patch(string name) => new(AccessTools.Method(typeof(OrbAccounting), name));
        foreach (var type in new[] { typeof(LightningOrb), typeof(FrostOrb), typeof(GlassOrb), typeof(DarkOrb), typeof(PlasmaOrb) })
        {
            var passive = AccessTools.DeclaredMethod(type, nameof(OrbModel.Passive));
            if (passive != null)
                harmony.Patch(passive, Patch(nameof(BeginPassive)),
                    postfix: type == typeof(DarkOrb) ? Patch(nameof(AfterDarkCharge)) : null, finalizer: Patch(nameof(End)));
            var evoke = AccessTools.DeclaredMethod(type, nameof(OrbModel.Evoke));
            if (evoke != null)
                harmony.Patch(evoke, Patch(nameof(BeginEvoke)), finalizer: Patch(nameof(End)));
        }
        harmony.Patch(AccessTools.Method(typeof(Hook), nameof(Hook.ModifyOrbValue)), postfix: Patch(nameof(MeasuredValue)));
    }

    private static void BeginPassive(OrbModel __instance, out Activation? __state) => Begin(__instance, false, out __state);
    private static void BeginEvoke(OrbModel __instance, out Activation? __state) => Begin(__instance, true, out __state);
    private static void Begin(OrbModel orb, bool evoke, out Activation? previous)
    {
        previous = current.Value;
        current.Value = null;
        Mod.Guard(() =>
        {
            if (Mod.Accounting is { } account && orb.CombatState == account.State)
                current.Value = new(account, orb, evoke);
        });
    }
    private static void End(Activation? __state) => current.Value = __state;

    private static void MeasuredValue(ICombatState combatState, OrbModel orb, decimal amount, decimal __result) => Mod.Guard(() =>
    {
        if (current.Value is not { } activation || activation.Orb != orb || activation.Battle.State != combatState) return;
        var holder = orb.Owner.Creature;
        var external = activation.Battle.AttributeOf(holder, CombatAccounting.Attribute.Focus)
            .Where(s => s.Units > 0 && s.Source.Player != Mod.OwnerSlot(holder)).ToArray();
        if (external.Length == 0) return;
        decimal focused = amount + holder.GetPowerAmount<FocusPower>();
        // Only use the known Focus conversion when it reproduces the game's observed output.
        if (Math.Max(0, focused) != __result) return;
        decimal bonus = __result - Math.Max(0, focused - external.Sum(s => s.Units));
        var effect = Mod.Orb(orb);
        activation.Values[__result] = Allocation.Split(external, bonus)
            .Select(s => s with { Source = new Origin(s.Source.Player, effect).Through(s.Source) }).ToArray();
    });

    private static void AfterDarkCharge(DarkOrb __instance) => Mod.Guard(() =>
    {
        if (current.Value is not { } activation || activation.Orb != __instance ||
            !activation.Values.TryGetValue(__instance.EvokeVal - activation.BeforeCharge, out var increase)) return;
        if (!activation.Battle.DarkCharge.TryGetValue(__instance, out var charge))
            activation.Battle.DarkCharge[__instance] = charge = new();
        charge.AddRange(increase);
    });

    private static Activation? FromOrb(Creature? holder) =>
        current.Value is { } activation && activation.Battle == Mod.Accounting &&
        ReferenceEquals(activation.Action, Mod.ActionInCombat()) && activation.Orb.Owner.Creature == holder
            ? activation : null;

    internal static Activation? Damage(Creature? dealer, CardModel? card, ValueProp props) =>
        card == null && props.HasFlag(ValueProp.Unpowered) ? FromOrb(dealer) : null;

    internal static Activation? Block(Creature receiver, CardModel? card) =>
        card == null && FromOrb(receiver) is { Orb: FrostOrb } activation ? activation : null;
}
