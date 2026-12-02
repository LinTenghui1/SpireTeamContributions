using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireTeamContributions;

[ModInitializer(nameof(Initialize))]
public static class Mod
{
    internal const string Version = "0.2.2";
    private static readonly Effect Unspecified = new("unspecified", "游戏未记录来源");
    private static readonly Effect CreatureDamage = new("creature_damage", "无具体牌名的伤害");
    private static readonly AsyncLocal<ActionSource?> CurrentAction = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    internal static SessionReport? Report { get; private set; }
    internal static Battle? Latest => Report?.Battles.LastOrDefault();
    private static readonly Dictionary<ulong, int> Slots = new();
    private static readonly HashSet<DamageResult> RecordedDamage = new(ReferenceEqualityComparer.Instance);
    private static CombatState? combat;
    private static RunState? run;
    private static Battle? battle;
    internal static CombatAccounting? Accounting { get; private set; }
    private static DateTimeOffset lastError;
    private static bool initialized;
    private static string? reportPath;

    public static void Initialize()
    {
        if (initialized)
            return;
        var harmony = new Harmony("SpireTeamContributions");
        try
        {
            Patch(harmony, typeof(CardModel), "OnPlayWrapper", nameof(BeginCard), finalizer: nameof(RestoreAction));
            Patch(harmony, typeof(PotionModel), "OnUseWrapper", nameof(BeginPotion), finalizer: nameof(RestoreAction));
            harmony.Patch(AccessTools.Method(typeof(Player), nameof(Player.AddPotionInternal)),
                postfix: new HarmonyMethod(AccessTools.Method(typeof(Mod), nameof(PotionSupplied))));
            DamageAccounting.Install(harmony);
            BlockAccounting.Install(harmony);
            StatusHooks.Install(harmony);
            CardSupport.Install(harmony);
            OrbAccounting.Install(harmony);
            Patch(harmony, typeof(Hook), "AfterDamageGiven", nameof(AfterDamageGiven));
            Patch(harmony, typeof(Creature), "HealInternal", nameof(BeforeHeal), nameof(AfterHeal));
            Patch(harmony, typeof(PlayerCombatState), "GainEnergy", nameof(BeforeEnergy), nameof(AfterEnergy));
            Patch(harmony, typeof(RunManager), "CleanUp", nameof(EndSession));
            var manager = CombatManager.Instance;
            manager.CombatSetUp += Setup;
            manager.History.Changed += HistoryChanged;
            manager.CombatWon += CombatWon;
            manager.CombatEnded += CombatEnded;
            RunManager.Instance.RunStarted += StartSession;
            initialized = true;
            GD.Print($"[SpireTeamContributions] v{Version} loaded");
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            LogError(error);
        }
    }

    private static void Patch(Harmony harmony, Type target, string method, string prefix,
        string? postfix = null, string? finalizer = null)
    {
        HarmonyMethod? Find(string? name) => name == null ? null :
            new HarmonyMethod(AccessTools.Method(typeof(Mod), name));
        var original = AccessTools.DeclaredMethod(target, method)
            ?? throw new MissingMethodException(target.FullName, method);
        harmony.Patch(original, Find(prefix), Find(postfix), finalizer: Find(finalizer));
    }

    private static void StartSession(RunState state) => Guard(() =>
    {
        if (ReferenceEquals(run, state))
            return;
        ClosePartial();
        run = state;
        Report = null;
        combat = null;
        battle = null;
        reportPath = null;
        Slots.Clear();
        Overlay.Hide();
        if (state.Players.Count < 2 || RunManager.Instance.NetService?.Type == NetGameType.Replay)
            return;
        var players = state.Players.Select((player, index) =>
        {
            int slot = index + 1;
            Slots[player.NetId] = slot;
            string name;
            try
            {
                name = PlatformUtil.GetPlayerNameRaw(RunManager.Instance.NetService?.Platform ?? PlatformType.None,
                    player.NetId);
            }
            catch
            {
                name = "";
            }
            if (string.IsNullOrWhiteSpace(name))
                name = $"玩家 {slot}";
            return new PlayerSlot(slot, PlainName(name),
                Display(() => player.Character.Title.GetFormattedText(), player.Character.Id.Entry));
        }).ToArray();
        Report = new(Version, DateTimeOffset.Now, players, Weights.Load());
        Overlay.Start();
    });

    private static void Setup(CombatState state) => Guard(() =>
    {
        if (state.RunState is RunState current && !ReferenceEquals(run, current))
            StartSession(current);
        if (Report == null || !ReferenceEquals(run, state.RunState) || ReferenceEquals(combat, state))
            return;
        ClosePartial();
        combat = state;
        RecordedDamage.Clear();
        var encounter = state.Encounter;
        string encounterName = encounter == null ? "未知遭遇" : encounter.Id.Entry;
        battle = new(Report.Battles.Count + 1, state.RunState.TotalFloor, encounterName, Report.Weights, Report.Players);
        Accounting = new(state, battle.Scoring);
        Report.Battles.Add(battle);
        Overlay.Refresh();
    });

    private static void CombatWon(CombatRoom _) => Guard(() => Finish("胜利"));
    private static void CombatEnded(CombatRoom _) => Guard(() => Finish("失败"));

    private static void ClosePartial()
    {
        if (battle != null)
            Finish("记录中断");
    }

    private static void Finish(string status)
    {
        if (battle == null)
            return;
        battle.Status = status;
        battle.Rounds = Math.Max(battle.Rounds, combat?.RoundNumber ?? 0);
        Accounting?.Dispose();
        Accounting = null;
        battle = null;
        combat = null;
        RecordedDamage.Clear();
        string result = Export();
        Overlay.SetStatus(result);
        Overlay.Refresh();
    }

    private static void EndSession() => Guard(() =>
    {
        ClosePartial();
        run = null;
        Report = null;
        reportPath = null;
        Slots.Clear();
        Overlay.Hide();
    });

    private static void HistoryChanged() => Guard(() =>
    {
        if (battle == null || combat == null)
            return;
        var entry = CombatManager.Instance.History.Entries.LastOrDefault();
        if (entry == null)
            return;
        battle.Rounds = Math.Max(battle.Rounds, combat.RoundNumber);
        switch (entry)
        {
            case MonsterPerformedMoveEntry move when Accounting is { } account:
                account.Stuns.Performed(account, move);
                break;
            case DamageReceivedEntry damage:
                RecordDamage(damage.Result, damage.Receiver, damage.Dealer, damage.CardSource);
                break;
            case BlockGainedEntry block when block.Receiver.IsPlayer:
                int receiver = Slot(block.Receiver.Player);
                var action = ActionInCombat();
                int giver = Slot(block.CardPlay?.Player);
                Effect? blockEffect = Card(block.CardPlay?.Card);
                var blockProviders = Allocation.One(new Origin(giver, blockEffect ?? Unspecified));
                if (giver == 0 && action is { Kind: ActionKind.Power, Providers: not null })
                {
                    giver = action.Player;
                    blockEffect = action.Effect;
                    blockProviders = action.Providers;
                }
                if (giver == 0 && action is { Kind: ActionKind.Potion or ActionKind.Card }
                    && (block.Receiver == action.Target || action.Target == null))
                {
                    giver = action.Player;
                    blockEffect = action.Effect;
                    blockProviders = Allocation.One(new(giver, blockEffect));
                }
                if (giver == 0 && OrbAccounting.Block(block.Receiver, block.CardPlay?.Card) is { } orb)
                {
                    giver = Slot(orb.Orb.Owner);
                    blockEffect = Orb(orb.Orb);
                    blockProviders = Allocation.One(new(giver, blockEffect));
                }
                Accounting?.AssignBlock(block.Receiver, block.Amount, blockProviders);
                if (giver == 0)
                    Add(Metric.UnknownBlockReceived, receiver, block.Amount, Unspecified);
                else if (giver == receiver)
                    Add(Metric.SelfBlock, receiver, block.Amount, blockEffect ?? Unspecified);
                else
                {
                    Add(Metric.AllyBlockGiven, giver, block.Amount, blockEffect ?? Unspecified, receiver);
                    Add(Metric.AllyBlockReceived, receiver, block.Amount, blockEffect ?? Unspecified, giver);
                }
                break;
            case PowerReceivedEntry power:
                int applier = Slot(Owner(power.Applier));
                if (ActionInCombat() is { Kind: ActionKind.Potion } potion &&
                    (power.Applier == null || (power.Applier == power.Actor && power.Actor == potion.Target)))
                    applier = potion.Player;
                int target = Slot(Owner(power.Actor));
                int stacks = (int)power.Amount;
                Accounting?.Applied(power.Power, power.Actor, power.Applier, stacks);
                if (applier == 0 || stacks == 0 || (stacks < 0 && !power.Power.AllowNegative))
                    break;
                var powerEffect = EffectFor("power", power.Power, () => power.Power.Title.GetFormattedText());
                switch (power.Power.GetTypeForAmount(stacks))
                {
                    case PowerType.Debuff when power.Actor.Side == CombatSide.Enemy:
                        Add(Metric.EnemyDebuffApplied, applier, Math.Abs(stacks), powerEffect);
                        break;
                    case PowerType.Buff when target != 0:
                        Add(target == applier ? Metric.SelfBuffApplied : Metric.AllyBuffApplied, applier,
                            Math.Abs(stacks), powerEffect, target == applier ? 0 : target);
                        break;
                }
                break;
            case CardPlayFinishedEntry played:
                var card = played.CardPlay.Card;
                Add(Metric.CardResolved, Slot(card.Owner), 1, Card(card)!);
                break;
            case PotionUsedEntry used:
                Add(Metric.PotionUsed, Slot(used.Potion.Owner), 1, Potion(used.Potion));
                break;
            case CardGeneratedEntry generated:
                int creator = Slot(generated.Creator);
                int recipient = Slot(generated.Card.Owner);
                if (creator != 0 && recipient != 0 && creator != recipient)
                    Add(Metric.AllyCardsGenerated, creator, 1, Card(generated.Card)!, recipient);
                break;
            case CardDrawnEntry drawn when !drawn.FromHandDraw:
                AddFromAction(Metric.AllyDrawByAction, Slot(drawn.Card.Owner), 1);
                break;
            case CardDrawnEntry drawn:
                Accounting?.HandDraw(drawn.Card.Owner);
                break;
        }
        Overlay.Refresh();
    });

    private static void AfterDamageGiven(ICombatState combatState, Creature? dealer, DamageResult results,
        Creature target, CardModel? cardSource) => Guard(() =>
    {
        if (battle == null || !ReferenceEquals(combatState, combat))
            return;
        // Damage history can omit the final hit once the last enemy reaches zero HP.
        RecordDamage(results, target, dealer, cardSource);
        battle.Rounds = Math.Max(battle.Rounds, combatState.RoundNumber);
        Overlay.Refresh();
    });

    private static void RecordDamage(DamageResult outcome, Creature receiver, Creature? dealer, CardModel? card)
    {
        if (!RecordedDamage.Add(outcome))
            return;
        var action = ActionInCombat();
        int attacker = Slot(dealer == null ? card?.Owner : Owner(dealer));
        bool potionHit = card == null && action is { Kind: ActionKind.Potion } && (dealer == null || attacker == action.Player);
        var orb = OrbAccounting.Damage(dealer, card, outcome.Props);
        var effect = Card(card) ?? (potionHit ? action!.Effect : orb != null ? Orb(orb.Orb) : CreatureDamage);
        if (potionHit) attacker = action!.Player;
        var account = Accounting;
        if (account?.TakeHit(outcome) is { } hit)
        {
            foreach (var change in hit.Changes)
            {
                account.Award(hit.Offense ? Resource.Damage : Resource.AllyBlock,
                    hit.Offense ? attacker : hit.Beneficiary,
                    change.Amount, change.Sources, isDamageAssist: hit.Offense);
            }
        }
        int defender = Slot(Owner(receiver));
        if (defender != 0)
        {
            Add(receiver.IsPlayer ? Metric.HpLost : Metric.PetHpLost, defender, outcome.UnblockedDamage, effect);
            if (potionHit && receiver.IsPlayer && attacker != defender)
                Add(Metric.AllyHpLostToPotion, attacker, outcome.UnblockedDamage, effect, defender);
            if (receiver.IsPlayer)
                Add(Metric.BlockAbsorbed, defender, outcome.BlockedDamage, CreatureDamage);
        }
        if (receiver.Side != CombatSide.Enemy)
            return;
        Portion[]? sources = null;
        if (card == null && action is { Kind: ActionKind.Power, Power: { } producer }
            && (dealer == null || dealer == producer.Owner || dealer == producer.Applier))
            sources = action.Providers;
        sources ??= Allocation.One(new(attacker, attacker == 0 ? Unspecified : effect));
        account?.Award(Resource.Damage, 0, outcome.UnblockedDamage, sources);
        if (attacker == 0)
        {
            Add(Metric.UnknownEnemyHpDamage, 0, outcome.UnblockedDamage, Unspecified);
            return;
        }
        Add(Metric.EnemyHpDamage, attacker, outcome.UnblockedDamage, effect);
        Add(Metric.EnemyBlockDamage, attacker, outcome.BlockedDamage, effect);
        if (outcome.WasTargetKilled && outcome.UnblockedDamage > 0)
            Add(Metric.EnemyFinishingHits, attacker, 1, effect);
    }

    internal enum ActionKind { Card, Potion, Power }
    internal sealed record ActionSource(CombatState? State, int Player, Effect Effect, ActionKind Kind,
        Creature? Target = null, PowerModel? Power = null, Portion[]? Providers = null, string Method = "",
        SessionReport? Session = null, Origin? PotionGrant = null, CardModel? Card = null, Origin? EnabledBy = null);

    internal static ActionSource? ActionInCombat() =>
        combat != null && ReferenceEquals(CurrentAction.Value?.State, combat) ? CurrentAction.Value : null;

    private static void BeginCard(CardModel __instance, Creature? target, out ActionSource? __state)
    {
        __state = CurrentAction.Value;
        Guard(() =>
        {
            if (combat != null && ReferenceEquals(__instance.Owner.Creature.CombatState, combat))
            {
                Accounting?.BeginPlay(__instance);
                var parent = CurrentAction.Value;
                Origin? enabled = parent is { Kind: ActionKind.Potion, Effect.Id: "potion:DISTILLED_CHAOS" } &&
                    parent.Target == __instance.Owner.Creature && parent.Player != Slot(__instance.Owner) ? parent.PotionGrant : null;
                CurrentAction.Value = new(combat, Slot(__instance.Owner), Card(__instance)!, ActionKind.Card, target,
                    Card: __instance, EnabledBy: enabled);
            }
        });
    }

    private static void BeginPotion(PotionModel __instance, Creature? target, out ActionSource? __state)
    {
        __state = CurrentAction.Value;
        Guard(() =>
        {
            if (Report != null && ReferenceEquals(__instance.Owner.RunState, run))
            {
                var origin = new Origin(Slot(__instance.Owner), Potion(__instance));
                CurrentAction.Value = new(combat, origin.Player, origin.Effect, ActionKind.Potion, target,
                    Session: Report, PotionGrant: origin);
            }
        });
    }

    private static void PotionSupplied(Player __instance, PotionModel potion, PotionProcureResult __result) => Guard(() =>
    {
        if (!__result.success || Report is not { } report || CurrentAction.Value is not { Kind: ActionKind.Potion } action ||
            action.Session != report || action.Target != __instance.Creature || action.Player == Slot(__instance)) return;
        report.PotionsSupplied.Add(new(action.Player, Slot(__instance), action.Effect, Potion(potion), run!.TotalFloor, battle?.Number));
        if (battle == null) Export();
        Overlay.Refresh();
    });

    internal static void BeginPower(PowerModel __instance, MethodBase __originalMethod, out ActionSource? __state)
    {
        __state = CurrentAction.Value;
        Guard(() =>
        {
            if (Accounting is { } a && __instance.IsMutable &&
                (__instance.Owner?.CombatState == a.State || (__instance.Owner == null && __instance.Applier?.CombatState == a.State)))
            {
                var sources = a.Sources(__instance);
                int sole = sources.Select(s => s.Source.Player).Distinct().Count() == 1 ? sources[0].Source.Player : 0;
                var item = __instance is TemporaryStrengthPower or TemporaryDexterityPower or TemporaryFocusPower &&
                    __originalMethod.Name is "BeforeApplied" or "AfterPowerAmountChanged"
                    ? CurrentAction.Value?.PotionGrant : null;
                CurrentAction.Value = new(a.State, sole, PowerEffect(__instance), ActionKind.Power,
                    Power: __instance, Providers: sources, Method: __originalMethod.Name, PotionGrant: item);
            }
        });
    }

    internal static void RestoreAction(ActionSource? __state) => CurrentAction.Value = __state;
    private static void BeforeHeal(Creature __instance, out int __state) => __state = __instance.CurrentHp;
    private static void AfterHeal(Creature __instance, int __state) => Guard(() =>
    {
        int healed = __instance.CurrentHp - __state;
        if (healed <= 0) return;
        if (__instance.PetOwner is { } owner && __instance == owner.Osty &&
            AllyPotionFor(owner, "potion:BONE_BREW") is { } support && Accounting is { } account)
            account.Pets.Gain(__instance, support, healed);
        if (!__instance.IsPlayer) return;
        int target = Slot(__instance.Player);
        if (target == 0)
            return;
        if (battle == null || combat == null || !CombatManager.Instance.IsInProgress || __instance.CombatState != combat)
        {
            if (Report is { } report && CurrentAction.Value is { Kind: ActionKind.Potion } potion &&
                potion.Session == report && potion.Player != target && potion.Target == __instance)
            {
                report.BetweenBattles.Credit(new(potion.Player, potion.Effect), Resource.AllyHealing, target, healed);
                Export();
                Overlay.Refresh();
            }
            return;
        }
        Add(Metric.HealingReceived, target, healed, ActionInCombat()?.Effect ?? Unspecified);
        AddFromAction(Metric.AllyHealingByAction, target, healed);
        Overlay.Refresh();
    });

    private static void BeforeEnergy(PlayerCombatState __instance, out int __state) => __state = __instance.Energy;
    private static void AfterEnergy(PlayerCombatState __instance, int __state) => Guard(() =>
    {
        if (battle == null || __instance.Energy <= __state || ActionInCombat() == null)
            return;
        var player = combat?.Players.FirstOrDefault(p => ReferenceEquals(p.PlayerCombatState, __instance));
        AddFromAction(Metric.AllyEnergyByAction, Slot(player), __instance.Energy - __state);
        Overlay.Refresh();
    });

    private static void AddFromAction(Metric metric, int target, int amount)
    {
        if (ActionInCombat() is not { } action || Accounting is not { } accounting || target == 0 || amount <= 0) return;
        var resource = metric switch
        {
            Metric.AllyHealingByAction => Resource.AllyHealing,
            Metric.AllyEnergyByAction => Resource.AllyEnergy,
            Metric.AllyDrawByAction => Resource.AllyDraw,
            _ => throw new ArgumentOutOfRangeException(nameof(metric))
        };
        var shares = action.Providers ?? Allocation.One(new(action.Player, action.Effect));
        if (action.Card is { } card && action.Player == target)
            shares = accounting.CurrentReplay(card) ?? (action.EnabledBy is { } item ? Allocation.One(item) : shares);
        accounting.Award(resource, target, amount, shares);
        foreach (var p in Allocation.Split(shares, amount))
            if (p.Source.Player != target) Add(metric, p.Source.Player, p.Units, p.Source.Effect, target);
    }

    private static void Add(Metric metric, int slot, decimal amount, Effect effect, int other = 0)
    {
        if (slot != 0 || metric == Metric.UnknownEnemyHpDamage)
            battle?.Add(metric, slot, amount, effect, other);
    }

    internal static int Slot(Player? player) =>
        player != null && Slots.TryGetValue(player.NetId, out int slot) ? slot : 0;

    private static Player? Owner(Creature? creature) => creature?.Player ?? creature?.PetOwner;
    internal static int OwnerSlot(Creature? creature) => Slot(Owner(creature));
    internal static Effect PowerEffect(PowerModel power) => EffectFor("power", power, () => power.Title.GetFormattedText());

    internal static Origin? AllyPotionFor(Player owner, string id) =>
        ActionInCombat() is { Kind: ActionKind.Potion, PotionGrant: { } grant } action &&
        grant.Effect.Id == id && grant.Player != 0 && grant.Player != Slot(owner) &&
        action.Target == owner.Creature ? grant : null;

    internal static Effect? Card(CardModel? card) =>
        card == null ? null : EffectFor("card", card, () => card.TitleLocString.GetFormattedText());

    private static Effect Potion(PotionModel potion) =>
        EffectFor("potion", potion, () => potion.Title.GetFormattedText());

    internal static Effect Orb(OrbModel orb) =>
        EffectFor("orb", orb, () => orb.Title.GetFormattedText());

    private static Effect EffectFor(string category, AbstractModel model, Func<string> title) =>
        new(category + ":" + model.Id.Entry, Display(title, model.Id.Entry));

    internal static string Display(Func<string> title, string fallback)
    {
        try
        {
            string value = title();
            return string.IsNullOrWhiteSpace(value) ? fallback : PlainName(value);
        }
        catch { return fallback; }
    }

    private static string PlainName(string value) =>
        new(value.Where(ch => !char.IsControl(ch)).Take(100).ToArray());

    internal static string Export()
    {
        if (Report == null || (Report.Battles.Count == 0 && !Report.BetweenBattles.Entries.Any() && Report.PotionsSupplied.Count == 0))
            return "有贡献记录后可导出";
        try
        {
            string directory = Path.Combine(OS.GetUserDataDir(), "spire-team-contributions");
            Directory.CreateDirectory(directory);
            reportPath ??= Path.Combine(directory,
                $"team-{Report.StartedAt:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}.json");
            string temporary = reportPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Report, JsonOptions));
            File.Move(temporary, reportPath, overwrite: true);
            return $"已导出 {Path.GetFileName(reportPath)}";
        }
        catch (Exception error)
        {
            LogError(error);
            return "导出失败，请查看游戏日志";
        }
    }

    internal static void OpenReports() => Guard(() =>
    {
        string directory = Path.Combine(OS.GetUserDataDir(), "spire-team-contributions");
        Directory.CreateDirectory(directory);
        if (OS.ShellOpen(directory) != Error.Ok)
            Overlay.SetStatus("无法打开报告目录");
    });

    internal static void Guard(Action action)
    {
        try { action(); }
        catch (Exception error) { LogError(error); }
    }

    private static void LogError(Exception error)
    {
        if (DateTimeOffset.UtcNow - lastError < TimeSpan.FromSeconds(5))
            return;
        lastError = DateTimeOffset.UtcNow;
        GD.PushWarning($"[SpireTeamContributions] {error}");
    }
}
