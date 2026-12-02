using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireTeamContributions;

internal static class BlockAccounting
{
    internal sealed record Credit(decimal BaseBlock, Portion[] Bonus, Portion[]? EnabledBy);
    private sealed class Gain(Creature target) { public Creature Target = target; public Credit? Credit; }
    private sealed class Product { public decimal Value = 1; }
    private static readonly AsyncLocal<Gain?> current = new();
    [ThreadStatic] private static Product? product;

    public static void Install(Harmony harmony)
    {
        var method = typeof(CreatureCmd).GetMethods().Single(m => m.Name == nameof(CreatureCmd.GainBlock) &&
            m.GetParameters()[1].ParameterType == typeof(decimal));
        var machine = method.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        HarmonyMethod Patch(string name) => new(AccessTools.Method(typeof(BlockAccounting), name));
        harmony.Patch(method, Patch(nameof(Begin)), finalizer: Patch(nameof(End)));
        harmony.Patch(AccessTools.Method(machine, "MoveNext"), transpiler: Patch(nameof(ObserveGain)));
        harmony.Patch(AccessTools.Method(typeof(Hook), nameof(Hook.ModifyBlock)), transpiler: Patch(nameof(ObserveMultiplier)));
    }

    private static void Begin(Creature creature, out Gain? __state)
    {
        __state = current.Value;
        current.Value = Mod.Accounting != null && creature.IsPlayer ? new(creature) : null;
    }
    private static void End(Gain? __state) => current.Value = __state;
    internal static Credit? Take(Creature target)
    {
        if (current.Value is not { } gain || gain.Target != target) return null;
        var result = gain.Credit;
        gain.Credit = null;
        return result;
    }

    private static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> code, Type type, string from, string to)
    {
        var original = AccessTools.Method(type, from);
        var observer = AccessTools.Method(typeof(BlockAccounting), to);
        int found = 0;
        foreach (var op in code)
        {
            if (op.Calls(original)) { op.opcode = OpCodes.Call; op.operand = observer; found++; }
            yield return op;
        }
        if (found != 1) throw new InvalidOperationException("Unsupported block calculation: " + from);
    }
    private static IEnumerable<CodeInstruction> ObserveGain(IEnumerable<CodeInstruction> instructions) =>
        Replace(instructions, typeof(Hook), nameof(Hook.ModifyBlock), nameof(Measure));
    private static IEnumerable<CodeInstruction> ObserveMultiplier(IEnumerable<CodeInstruction> instructions) =>
        Replace(instructions, typeof(AbstractModel), nameof(AbstractModel.ModifyBlockMultiplicative), nameof(Multiply));
    private static decimal Multiply(AbstractModel model, Creature target, decimal amount, ValueProp props,
        CardModel? card, CardPlay? play)
    {
        decimal value = model.ModifyBlockMultiplicative(target, amount, props, card, play);
        if (product != null) product.Value *= value;
        return value;
    }

    private static decimal Measure(ICombatState state, Creature target, decimal amount, ValueProp props,
        CardModel? card, CardPlay? play, out IEnumerable<AbstractModel> modifiers)
    {
        var gain = current.Value;
        var account = Mod.Accounting;
        if (gain?.Target != target || account?.State != state)
            return Hook.ModifyBlock(state, target, amount, props, card, play, out modifiers);
        var previous = product;
        var factors = new Product();
        product = factors;
        decimal actual;
        try { actual = Hook.ModifyBlock(state, target, amount, props, card, play, out modifiers); }
        finally { product = previous; }
        Mod.Guard(() =>
        {
            var holder = card?.Owner.Creature ?? target;
            var dex = props.IsPoweredCardOrMonsterMoveBlock() ? account.AttributeOf(holder, CombatAccounting.Attribute.Dexterity)
                .Where(s => s.Units > 0 && s.Source.Player != Mod.OwnerSlot(holder)).ToArray() : Array.Empty<Portion>();
            var raw = card == null
                ? OrbAccounting.Block(target, card)?.Bonus(amount) ?? Array.Empty<Portion>()
                : play?.Card == card ? account.Cards.Block(card, amount, props) : Array.Empty<Portion>();
            var enabled = play == null ? null : account.ReplayFor(play);
            if (enabled == null && Mod.ActionInCombat() is { EnabledBy: { } origin, Card: { } active } && active == card)
                enabled = Allocation.One(origin);
            if (dex.Length > 0 || raw.Length > 0 || enabled != null)
            {
                decimal withoutRaw = raw.Length == 0 ? actual : Hook.ModifyBlock(state, target,
                    amount - raw.Sum(s => s.Units), props, card, play, out _);
                decimal without = decimal.Floor(Math.Max(0, withoutRaw - dex.Sum(s => s.Units) * factors.Value));
                decimal rawBonus = Math.Max(0, decimal.Floor(actual) - decimal.Floor(withoutRaw));
                var bonus = Allocation.Split(raw, rawBonus)
                    .Concat(Allocation.Split(dex, decimal.Floor(withoutRaw) - without)).ToArray();
                gain.Credit = new(without, bonus, enabled);
            }
        });
        return actual;
    }
}
