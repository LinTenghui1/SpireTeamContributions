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
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireTeamContributions;

internal sealed record Adjustment(Portion[] Sources, decimal Amount);
internal sealed record HitCredit(bool Offense, int Beneficiary, List<Adjustment> Changes);

// Only the committed Damage command enters this scope. Intent rendering and card previews never enter it.
internal static class DamageAccounting
{
    private sealed class Command { public Evaluation? Next; }
    private static readonly AsyncLocal<Command?> Current = new();
    [ThreadStatic] private static Evaluation? calculating;
    [ThreadStatic] private static PowerModel? previewWithoutBuffer, previewWithoutIntangible;
    [ThreadStatic] private static (Creature Pet, int Hp)? previewPet;
    private static readonly MethodInfo damagePipeline = AccessTools.Method(typeof(Hook), "ModifyDamageInternal");
    private static readonly MethodInfo resultBuilder = AccessTools.Method(typeof(CreatureCmd), "GetDamageResults");

    public static void Install(Harmony harmony)
    {
        var core = typeof(CreatureCmd).GetMethods().Single(m => m.Name == "Damage" && m.GetParameters().Length == 8
            && m.GetParameters()[1].ParameterType.GetGenericArguments().FirstOrDefault()?.Name == "DamageTargetData");
        var machine = core.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        harmony.Patch(core, Method(nameof(Begin)), finalizer: Method(nameof(End)));
        harmony.Patch(AccessTools.Method(machine, "MoveNext"), transpiler: Method(nameof(ObserveCommand)));
        harmony.Patch(damagePipeline, Method(nameof(SetBase)), transpiler: Method(nameof(ObserveModifiers)));
        foreach (var name in new[] { "ModifyWeakMultiplier", "ModifyVulnerableMultiplier" })
            harmony.Patch(AccessTools.Method(typeof(DebilitatePower), name), postfix: Method(nameof(Amplified)));
        harmony.Patch(AccessTools.Method(typeof(BufferPower), nameof(AbstractModel.ModifyHpLostAfterOstyLate)),
            postfix: Method(nameof(ProtectionPreview)));
        harmony.Patch(AccessTools.Method(typeof(IntangiblePower), nameof(AbstractModel.ModifyHpLostAfterOsty)),
            postfix: Method(nameof(ProtectionPreview)));
        harmony.Patch(AccessTools.Method(typeof(DieForYouPower), nameof(DieForYouPower.ModifyUnblockedDamageTarget)),
            postfix: Method(nameof(RedirectPreview)));
        harmony.Patch(AccessTools.Method(typeof(Creature), nameof(Creature.LoseHpInternal)),
            postfix: Method(nameof(PetHpPreview)));
    }

    private static HarmonyMethod Method(string name) => new(AccessTools.Method(typeof(DamageAccounting), name));
    private static void ProtectionPreview(PowerModel __instance, decimal amount, ref decimal __result)
    {
        if (__instance == previewWithoutBuffer || __instance == previewWithoutIntangible) __result = amount;
    }
    private static void RedirectPreview(DieForYouPower __instance, Creature target, ref Creature __result)
    {
        if (previewPet is { Hp: 0 } reduced && __result == reduced.Pet && __instance.Owner == reduced.Pet)
            __result = target;
    }
    private static void PetHpPreview(Creature __instance, decimal amount, bool dryRun, ref HpLossResult __result)
    {
        if (!dryRun || previewPet is not { } reduced || reduced.Pet != __instance) return;
        int attempted = (int)Math.Clamp(amount, 0m, 999999999m);
        __result.hpLost = Math.Min(attempted, reduced.Hp);
        __result.killed = attempted >= reduced.Hp;
        __result.overkillAmount = Math.Max(0, attempted - reduced.Hp);
    }
    private static void Begin(out Command? __state)
    {
        __state = Current.Value;
        Current.Value = Mod.Accounting == null ? null : new Command();
    }
    private static void End(Command? __state) => Current.Value = __state;
    private static void SetBase(decimal damage)
    {
        if (calculating != null) calculating.Base = damage;
    }

    private static IEnumerable<CodeInstruction> ObserveCommand(IEnumerable<CodeInstruction> instructions)
    {
        int starts = 0, ends = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo m && m.DeclaringType == typeof(Hook) && m.Name == nameof(Hook.ModifyDamage))
            {
                instruction.operand = AccessTools.Method(typeof(DamageAccounting), nameof(Measure));
                starts++;
            }
            yield return instruction;
            if (instruction.Calls(resultBuilder))
            {
                yield return new(OpCodes.Call, AccessTools.Method(typeof(DamageAccounting), nameof(Attach)));
                ends++;
            }
        }
        if (starts != 1 || ends != 1) throw new InvalidOperationException("Unsupported combat damage pipeline");
    }

    private static IEnumerable<CodeInstruction> ObserveModifiers(IEnumerable<CodeInstruction> instructions)
    {
        var methods = new Dictionary<string, string>
        {
            [nameof(AbstractModel.ModifyDamageAdditive)] = nameof(Additive),
            [nameof(AbstractModel.ModifyDamageMultiplicative)] = nameof(Multiplicative),
            [nameof(AbstractModel.ModifyDamageMultiplicativeLate)] = nameof(Late),
            [nameof(AbstractModel.ModifyDamageCap)] = nameof(Cap)
        };
        int count = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.operand is MethodInfo method && method.DeclaringType == typeof(AbstractModel)
                && methods.TryGetValue(method.Name, out string? observer))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(DamageAccounting), observer);
                count++;
            }
            yield return instruction;
        }
        if (count != 4) throw new InvalidOperationException("Unsupported damage modifier ordering");
    }

    internal static decimal Measure(IRunState run, ICombatState? combat, Creature? target, Creature? dealer,
        decimal damage, ValueProp props, CardModel? card, CardPlay? play, ModifyDamageHookType flags,
        CardPreviewMode preview, out IEnumerable<AbstractModel> modifiers)
    {
        var command = Current.Value;
        var accounting = Mod.Accounting;
        var previous = calculating;
        var trace = command != null && target != null && accounting != null && accounting.State == combat
            ? new Evaluation(accounting, target, dealer, props, card, play, flags, damage) { Base = damage } : null;
        calculating = trace;
        try
        {
            decimal actual = Hook.ModifyDamage(run, combat, target, dealer, damage, props, card, play,
                flags, preview, out modifiers);
            if (trace != null) trace.Actual = actual;
            if (command != null) command.Next = trace;
            return actual;
        }
        finally { calculating = previous; }
    }

    internal static DamageResults Attach(DamageResults results)
    {
        var command = Current.Value;
        if (command?.Next is { } trace)
        {
            command.Next = null;
            Mod.Guard(() => trace.Attach(results));
        }
        return results;
    }

    private static decimal Additive(AbstractModel model, Creature? target, decimal amount, ValueProp props,
        Creature? dealer, CardModel? card, CardPlay? play)
    {
        decimal value = model.ModifyDamageAdditive(target, amount, props, dealer, card, play);
        if (calculating != null && value != 0) Mod.Guard(() => calculating.Record(model, Op.Add, value));
        return value;
    }
    private static decimal Multiplicative(AbstractModel model, Creature? target, decimal amount, ValueProp props,
        Creature? dealer, CardModel? card, CardPlay? play)
    {
        if (calculating != null) calculating.Helper = null;
        decimal value = model.ModifyDamageMultiplicative(target, amount, props, dealer, card, play);
        if (calculating != null && value != 1) Mod.Guard(() => calculating.Record(model, Op.Multiply, value));
        return value;
    }
    private static decimal Late(AbstractModel model, Creature? target, decimal amount, ValueProp props,
        Creature? dealer, CardModel? card, CardPlay? play)
    {
        if (calculating != null) calculating.Helper = null;
        decimal value = model.ModifyDamageMultiplicativeLate(target, amount, props, dealer, card, play);
        if (calculating != null && value != 1) Mod.Guard(() => calculating.Record(model, Op.Multiply, value));
        return value;
    }
    private static decimal Cap(AbstractModel model, Creature? target, ValueProp props, Creature? dealer,
        CardModel? card, CardPlay? play)
    {
        decimal value = model.ModifyDamageCap(target, props, dealer, card, play);
        if (calculating != null && value != decimal.MaxValue) Mod.Guard(() => calculating.Record(model, Op.Cap, value));
        return value;
    }
    private static void Amplified(DebilitatePower __instance, decimal amount, decimal __result)
    {
        if (calculating != null && __result != amount) calculating.Helper = (__instance, amount);
    }

    private enum Op { Add, Multiply, Cap }
    private sealed record Step(Op Operation, decimal Enabled, decimal Disabled, int Group, int Helper = -1,
        decimal BeforeHelper = 0);

    private sealed class Evaluation(CombatAccounting accounting, Creature target, Creature? dealer,
        ValueProp props, CardModel? card, CardPlay? play, ModifyDamageHookType flags, decimal input)
    {
        internal decimal Base, Actual;
        internal (PowerModel Power, decimal Before)? Helper;
        private readonly List<Step> steps = new();
        private readonly List<Portion[]> groups = new();
        private readonly Dictionary<PowerModel, int> byPower = new();
        private readonly List<int> required = new();

        private int Group(PowerModel? p)
        {
            if (p == null || p.Owner == null) return -1;
            if (byPower.TryGetValue(p, out int existing)) return existing;
            var shares = accounting.Sources(p);
            if (!shares.Any(s => s.Source.Player > 0)) return -1;
            // A personal buff that the attacker provided to themselves stays in their base damage.
            if (p.Owner.Side == CombatSide.Player && shares.All(s => s.Source.Player == Mod.OwnerSlot(p.Owner)))
                return -1;
            groups.Add(shares);
            return byPower[p] = groups.Count - 1;
        }

        private void Require(Portion[]? shares)
        {
            if (shares == null || !shares.Any(s => s.Source.Player > 0)) return;
            int index = groups.FindIndex(g => g.SequenceEqual(shares));
            if (index < 0) { index = groups.Count; groups.Add(shares); }
            required.Add(index);
        }

        private void CardConditions()
        {
            if (play == null || play.Card != card || target.Side != CombatSide.Enemy) return;
            if (Mod.ActionInCombat() is { EnabledBy: { } grant, Card: { } active } && active == card)
                Require(Allocation.One(grant));
            Require(accounting.ReplayFor(play));
            var extraHit = accounting.DismantleBonus(play, target);
            Require(extraHit);
            PowerModel? condition = card switch
            {
                Bully => target.GetPower<VulnerablePower>(),
                TimesUp => target.GetPower<DoomPower>(),
                _ => null
            };
            if (condition == null || card.DynamicVars.CalculatedDamage.Calculate(target) != input) return;
            int group = Group(condition);
            if (group < 0) return;
            decimal without = card.DynamicVars.CalculationBase.BaseValue;
            if (card.Enchantment is { } enchant)
            {
                if (flags.HasFlag(ModifyDamageHookType.Additive)) without += enchant.EnchantDamageAdditive(without, props);
                if (flags.HasFlag(ModifyDamageHookType.Multiplicative)) without *= enchant.EnchantDamageMultiplicative(without, props);
            }
            steps.Insert(0, new(Op.Add, 0, without - Base, group));
        }

        private decimal EnchantedBase(decimal value)
        {
            if (card?.Enchantment is not { } enchantment) return value;
            if (flags.HasFlag(ModifyDamageHookType.Additive))
                value += enchantment.EnchantDamageAdditive(value, props);
            if (flags.HasFlag(ModifyDamageHookType.Multiplicative))
                value *= enchantment.EnchantDamageMultiplicative(value, props);
            return value;
        }

        internal void Record(AbstractModel model, Op operation, decimal value)
        {
            decimal neutral = operation switch { Op.Add => 0m, Op.Multiply => 1m, _ => decimal.MaxValue };
            // Strength uses a signed ledger, including removal of pre-existing positive enemy strength.
            int group = model is StrengthPower ? -1 : Group(model as PowerModel);
            int helper = -1;
            decimal before = value;
            if (operation == Op.Multiply && Helper is { } pair)
            {
                helper = Group(pair.Power);
                before = pair.Before;
                Helper = null;
            }
            steps.Add(new(operation, value, neutral, group, helper, before));
        }

        internal void Attach(DamageResults results)
        {
            if (results.original.OriginalTarget != target || accounting != Mod.Accounting) return;
            bool offense = target.Side == CombatSide.Enemy;
            if (!offense && !target.IsPlayer) return;
            CardConditions();
            var baseChanges = Array.Empty<Portion>();
            if (offense && card != null && play?.Card == card)
                baseChanges = accounting.Cards.Damage(card, input, props);
            if (offense && OrbAccounting.Damage(dealer, card, props) is { } orb)
            {
                if (orb.EnabledBy is { } source) Require(Allocation.One(source));
                baseChanges = orb.Bonus(input);
            }
            int baseStart = groups.Count;
            foreach (var change in baseChanges) groups.Add(Allocation.One(change.Source));
            if (flags.HasFlag(ModifyDamageHookType.Additive) && props.IsPoweredAttack())
            {
                int index = steps.FindIndex(s => s.Operation != Op.Add);
                if (index < 0) index = steps.Count;
                var strengths = accounting.AttributeOf(dealer, CombatAccounting.Attribute.Strength)
                    .Where(s => dealer?.Side != CombatSide.Player || s.Source.Player != Mod.OwnerSlot(dealer))
                    .GroupBy(s => (s.Source.Effect, Sign: Math.Sign(s.Units)));
                foreach (var strength in strengths)
                {
                    decimal delta = strength.Sum(s => s.Units);
                    groups.Add(strength.Select(s => s with { Units = Math.Abs(s.Units) }).ToArray());
                    steps.Insert(index++, new(Op.Add, 0m, -delta, groups.Count - 1));
                }
            }
            var buffer = target.GetPower<BufferPower>();
            var intangible = target.GetPower<IntangiblePower>();
            int bufferGroup = Group(buffer), intangibleGroup = Group(intangible);
            var pet = !offense ? target.Player?.Osty : null;
            int petGroup = -1;
            int naturalPetHp = 0;
            if (pet is { IsAlive: true } && props.IsPoweredAttack() && accounting.Pets.Remaining(pet) is { } reserve)
            {
                petGroup = groups.Count;
                groups.Add(reserve);
                naturalPetHp = Math.Max(0, pet.CurrentHp - (int)reserve.Sum(s => s.Units));
            }
            if (groups.Count == 0) return;
            int actualHp = results.AllResults().Where(r => r.Receiver == target).Sum(r => r.UnblockedDamage);
            var cache = new Dictionary<(decimal, bool, bool, bool), decimal> { [(Actual, false, false, false)] = actualHp };
            decimal Effective(bool[] on)
            {
                if (required.Any(i => !on[i])) return 0;
                decimal removed = 0;
                for (int i = 0; i < baseChanges.Length; i++)
                    if (!on[baseStart + i]) removed += baseChanges[i].Units;
                decimal value = removed == 0 ? Base : EnchantedBase(input - removed);
                foreach (var step in steps)
                {
                    decimal factor = step.Group < 0 || on[step.Group]
                        ? (step.Helper >= 0 && !on[step.Helper] ? step.BeforeHelper : step.Enabled)
                        : step.Disabled;
                    value = step.Operation switch
                    {
                        Op.Add => value + factor,
                        Op.Multiply => value * factor,
                        _ => Math.Min(value, factor)
                    };
                }
                value = Math.Max(0m, value);
                bool withoutBuffer = bufferGroup >= 0 && !on[bufferGroup];
                bool withoutIntangible = intangibleGroup >= 0 && !on[intangibleGroup];
                bool withoutPetReserve = petGroup >= 0 && !on[petGroup];
                var key = (value, withoutBuffer, withoutIntangible, withoutPetReserve);
                if (!cache.TryGetValue(key, out decimal hp))
                {
                    // Only these synchronous, read-only previews may omit a source. Live damage retains every hook.
                    var previous = (previewWithoutBuffer, previewWithoutIntangible, previewPet);
                    try
                    {
                        previewWithoutBuffer = withoutBuffer ? buffer : null;
                        previewWithoutIntangible = withoutIntangible ? intangible : null;
                        previewPet = withoutPetReserve ? (pet!, naturalPetHp) : null;
                        var preview = CreatureCmd.GetDamageResultsPreview(accounting.State.RunState, accounting.State,
                            target, value, props, dealer, card!);
                        cache[key] = hp = preview.Where(r => r.Receiver == target).Sum(r => r.UnblockedDamage);
                    }
                    finally { (previewWithoutBuffer, previewWithoutIntangible, previewPet) = previous; }
                }
                return offense ? hp : -hp;
            }
            var deltas = Marginals.Calculate(groups.Count, Effective);
            var changes = groups.Select((s, i) => new Adjustment(s, deltas[i])).Where(a => a.Amount != 0).ToList();
            accounting.CaptureHit(results.original, new(offense, Mod.OwnerSlot(target), changes));
        }
    }
}

internal static class Marginals
{
    internal static decimal[] Calculate(int count, Func<bool[], decimal> value)
    {
        var on = new bool[count];
        var result = new decimal[count];
        decimal baseline = value(on);
        if (count <= 7)
        {
            // Shapley weights split overlapping effects independently of game hook registration order.
            int end = 1 << count;
            var outcomes = new decimal[end];
            for (int mask = 0; mask < end; mask++)
            {
                for (int i = 0; i < count; i++) on[i] = (mask & (1 << i)) != 0;
                outcomes[mask] = value(on);
            }
            for (int mask = 0; mask < end - 1; mask++)
            {
                int members = System.Numerics.BitOperations.PopCount((uint)mask);
                decimal weight = 1m / (count * Choose(count - 1, members));
                for (int i = 0; i < count; i++)
                    if ((mask & (1 << i)) == 0)
                        result[i] += (outcomes[mask | (1 << i)] - outcomes[mask]) * weight;
            }
        }
        else
        {
            // A deterministic bounded sample of orders for unusually dense modded combats.
            int starts = Math.Min(count, 8);
            for (int direction = -1; direction <= 1; direction += 2)
                for (int s = 0; s < starts; s++)
                {
                    Array.Clear(on);
                    decimal previous = baseline;
                    for (int j = 0; j < count; j++)
                    {
                        int i = (s * count / starts + direction * j + count) % count;
                        on[i] = true;
                        decimal next = value(on);
                        result[i] += (next - previous) / (2 * starts);
                        previous = next;
                    }
                }
        }
        Array.Fill(on, true);
        for (int i = 0; i < count; i++) result[i] = decimal.Round(result[i], 12);
        if (count > 0)
        {
            decimal largest = result.Max(Math.Abs);
            result[Array.FindIndex(result, v => Math.Abs(v) == largest)] += value(on) - baseline - result.Sum();
        }
        return result;
    }
    private static int Choose(int n, int k)
    {
        int result = 1;
        for (int i = 1; i <= k; i++) result = result * (n - i + 1) / i;
        return result;
    }
}
