using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;

namespace SpireTeamContributions;

internal static class StatusHooks
{
    [ThreadStatic] internal static Creature? Absorbing;
    [ThreadStatic] private static List<Portion>? handExtras;
    private static readonly AsyncLocal<HashSet<Creature>?> Doomed = new();
    private static readonly HashSet<MethodInfo> Patched = new();
    private static readonly HashSet<Type> Types = new();
    private static Harmony harmony = null!;

    public static void Install(Harmony instance)
    {
        harmony = instance;
        HookMethod(typeof(Creature), "DamageBlockInternal", nameof(BeginBlockDamage), finalizer: nameof(EndBlockDamage));
        HookMethod(typeof(Creature), "StunInternal", nameof(BeforeStun), nameof(AfterStun));
        HookMethod(typeof(PowerModel), "RemoveInternal", nameof(PowerRemoved));
        HookMethod(typeof(DoomPower), "DoomKill", nameof(BeginDoom), finalizer: nameof(EndDoom));
        HookMethod(typeof(Creature), "LoseHpInternal", nameof(BeforeLoseHp), nameof(AfterLoseHp));
        HookMethod(typeof(Hook), "ModifyHandDraw", nameof(BeginHandCount), nameof(HandCount), nameof(EndHandCount));
        HookMethod(typeof(TagTeamPower), "ModifyCardPlayCount", postfix: nameof(RepeatCount));
        HookMethod(typeof(DuplicationPower), "ModifyCardPlayCount", postfix: nameof(RepeatCount));
        // These methods can apply Strength before the parent emits its first history entry.
        Watch(typeof(TemporaryStrengthPower));
        Watch(typeof(TemporaryDexterityPower));
        Watch(typeof(TemporaryFocusPower));
    }

    private static void HookMethod(Type type, string name, string? prefix = null, string? postfix = null, string? finalizer = null)
    {
        HarmonyMethod? Find(string? patch) => patch == null ? null : new(AccessTools.Method(typeof(StatusHooks), patch));
        harmony.Patch(AccessTools.Method(type, name), Find(prefix), Find(postfix), finalizer: Find(finalizer));
    }

    public static void Watch(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        for (var t = type; t != null && t != typeof(PowerModel) && Types.Add(t); t = t.BaseType)
        {
            foreach (var method in t.GetMethods(flags))
            {
                if (method.Name is nameof(AbstractModel.ModifyHandDraw) or nameof(AbstractModel.ModifyHandDrawLate))
                {
                    if (Patched.Add(method))
                        Mod.Guard(() => harmony.Patch(method, postfix: new(AccessTools.Method(typeof(StatusHooks), nameof(HandModifier)))));
                    continue;
                }
                if (!typeof(Task).IsAssignableFrom(method.ReturnType) || method.IsAbstract || method.ContainsGenericParameters
                    || method.IsDefined(typeof(CompilerGeneratedAttribute)) || !Patched.Add(method)) continue;
                // Scope the producer across awaits. A nested trigger obtains its own source.
                Mod.Guard(() => harmony.Patch(method, new(AccessTools.Method(typeof(Mod), nameof(Mod.BeginPower))),
                    finalizer: new(AccessTools.Method(typeof(Mod), nameof(Mod.RestoreAction)))));
            }
        }
    }

    private static void BeginBlockDamage(Creature __instance, bool dryRun, out Creature? __state)
    {
        __state = Absorbing;
        Absorbing = dryRun ? null : __instance;
    }
    private static void EndBlockDamage(Creature? __state) => Absorbing = __state;
    private static void PowerRemoved(PowerModel __instance) => Mod.Guard(() => Mod.Accounting?.Removed(__instance));

    private static void BeforeStun(Creature __instance, out MoveState? __state) =>
        __state = Mod.ActionInCombat() != null ? __instance.Monster?.NextMove : null;
    private static void AfterStun(Creature __instance, MoveState? __state) => Mod.Guard(() =>
    {
        if (__state != null && __instance.Side == CombatSide.Enemy && Mod.ActionInCombat() is { } source &&
            Mod.Accounting is { } a && __instance.CombatState == a.State)
            a.Stuns.Applied(a, __instance, __state, __instance.Monster!.NextMove, source);
    });

    private static void BeginDoom(IReadOnlyList<Creature> creatures, out HashSet<Creature>? __state)
    {
        __state = Doomed.Value;
        Doomed.Value = Mod.Accounting == null ? null : creatures.ToHashSet();
    }
    private static void EndDoom(HashSet<Creature>? __state) => Doomed.Value = __state;
    private static void BeforeLoseHp(Creature __instance, bool dryRun, out int __state) =>
        __state = !dryRun && Doomed.Value?.Contains(__instance) == true ? __instance.CurrentHp : 0;
    private static void AfterLoseHp(Creature __instance, int __state) => Mod.Guard(() =>
    {
        if (__state <= 0 || __instance.CurrentHp != 0 || __instance.Side != CombatSide.Enemy
            || Mod.Accounting is not { } a || a.State != __instance.CombatState
            || Doomed.Value?.Remove(__instance) != true || __instance.GetPower<DoomPower>() is not { } doom) return;
        a.Award(Resource.Damage, 0, __state, a.Sources(doom));
        Overlay.Refresh();
    });

    private static void BeginHandCount(ICombatState combatState, out List<Portion>? __state)
    {
        __state = handExtras;
        handExtras = Mod.Accounting?.State == combatState ? new() : null;
    }
    private static void EndHandCount(List<Portion>? __state) => handExtras = __state;
    private static void HandModifier(PowerModel __instance, Player __0, decimal __1, decimal __result) => Mod.Guard(() =>
    {
        if (handExtras == null || __result <= __1 || Mod.Accounting is not { } a) return;
        int recipient = Mod.Slot(__0);
        handExtras.AddRange(Allocation.Split(a.Sources(__instance), __result - __1)
            .Where(s => s.Source.Player > 0 && s.Source.Player != recipient));
    });
    private static void HandCount(Player player, decimal __result) => Mod.Guard(() =>
    {
        if (handExtras != null) Mod.Accounting?.SetDrawAllowance(player, __result, handExtras);
    });

    private static void RepeatCount(PowerModel __instance, CardModel card, int playCount, int __result)
        => Mod.Guard(() =>
    {
        if (Mod.Accounting is not { } a || a.State != card.Owner.Creature.CombatState || __result <= playCount) return;
        var sources = a.Sources(__instance);
        if (__instance is DuplicationPower && sources.All(s => s.Source.Player == Mod.Slot(card.Owner))) return;
        a.Replay(card, playCount, __result, sources);
    });
}
