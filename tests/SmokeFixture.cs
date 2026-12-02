using System;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.ValueProps;

[ModInitializer(nameof(Initialize))]
public static class SmokeFixture
{
    public static void Initialize() => Callable.From(() => _ = Exercise()).CallDeferred();

    private static async Task Exercise()
    {
        var game = NGame.Instance!;
        try
        {
            await game.GameStartupComplete;
            string directory = Path.Combine(OS.GetUserDataDir(), "spire-team-contributions");
            var existingReports = Directory.Exists(directory) ? Directory.GetFiles(directory, "team-*.json") : Array.Empty<string>();
            var a = Player.CreateForNewRun<Ironclad>(UnlockState.all, 1);
            var b = Player.CreateForNewRun<Silent>(UnlockState.all, 2);
            var state = RunState.CreateForTest(new[] { a, b }, seed: "SMOKE22");
            var run = RunManager.Instance;
            run.SetUpTest(state, new NetSingleplayerGameService());
            run.Launch();
            var combat = new CombatState(runState: state);
            combat.AddPlayer(a);
            combat.AddPlayer(b);
            var manager = CombatManager.Instance;
            manager.SetUpCombat(combat);
            var enemy = new Creature(ModelDb.Monster<BigDummy>().ToMutable(), CombatSide.Enemy, null);
            var card = combat.CreateCard(a.Character.StartingDeck.First(), a);
            var play = new CardPlay
            {
                Card = card, Player = a, Target = b.Creature, ResultPile = PileType.Discard,
                Resources = default!, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1
            };
            var history = manager.History;
            var firstHit = new DamageResult(enemy, ValueProp.Unpowered)
            {
                UnblockedDamage = 7, BlockedDamage = 3
            };
            history.DamageReceived(combat, enemy, a.Creature, firstHit, card);
            await Hook.AfterDamageGiven(new ThrowingPlayerChoiceContext(), combat, a.Creature,
                firstHit, ValueProp.Unpowered, enemy, card);
            // The last strike only reaches the hook when the base game skips combat history.
            var lastHit = new DamageResult(enemy, ValueProp.Unpowered)
            {
                UnblockedDamage = 4, OverkillDamage = 13, WasTargetKilled = true
            };
            await Hook.AfterDamageGiven(new ThrowingPlayerChoiceContext(), combat, a.Creature,
                lastHit, ValueProp.Unpowered, enemy, card);
            history.DamageReceived(combat, enemy, null, new DamageResult(enemy, ValueProp.Unpowered)
            {
                UnblockedDamage = 5
            }, null);
            history.DamageReceived(combat, a.Creature, enemy, new DamageResult(a.Creature, ValueProp.Unpowered)
            {
                UnblockedDamage = 3, BlockedDamage = 4
            }, null);
            history.BlockGained(combat, b.Creature, 6, ValueProp.Unpowered, play);
            history.BlockGained(combat, a.Creature, 8, ValueProp.Unpowered, null);
            history.CardPlayFinished(combat, play);
            var copiedCard = combat.CreateCard(b.Character.StartingDeck.First(), b);
            history.CardGenerated(combat, copiedCard, a);
            var power = ModelDb.Power<VulnerablePower>().ToMutable();
            power.ApplyInternal(enemy, 2, true);
            history.PowerReceived(combat, power, 2, a.Creature);
            history.PowerReceived(combat, power, -1, a.Creature);

            Type mod = AccessTools.TypeByName("SpireTeamContributions.Mod");
            var turnState = AccessTools.Field(typeof(CombatManager), "_turnState").GetValue(manager)!;
            AccessTools.Property(turnState.GetType(), "IsInProgress").SetValue(turnState, true);
            var context = new object?[] { card, b.Creature, null };
            AccessTools.Method(mod, "BeginCard").Invoke(null, context);
            await Task.Yield();
            b.Creature.SetCurrentHpInternal(b.Creature.MaxHp - 2);
            b.Creature.HealInternal(5);
            b.PlayerCombatState!.GainEnergy(1);
            history.CardDrawn(combat, copiedCard, fromHandDraw: false);
            history.CardDrawn(combat, copiedCard, fromHandDraw: true);
            AccessTools.Method(mod, "RestoreAction").Invoke(null, new[] { context[2] });
            b.PlayerCombatState.GainEnergy(1);

            var toggle = game.GetNode("SpireTeamContributions/ContributionOverlay").GetChild<Button>(0);
            toggle.EmitSignal(BaseButton.SignalName.Pressed);
            var ui = game.GetNode("SpireTeamContributions/ContributionOverlay").GetChild<PanelContainer>(1);
            if (!ui.Visible || !Labels(ui).Any(label => label.Text.Contains("实际伤害 11")))
                throw new InvalidOperationException("Combat overlay did not render the expected summary");

            AccessTools.Method(mod, "CombatWon").Invoke(null, new object?[] { null });
            using var json = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(directory, "team-*.json").Except(existingReports).Single()));
            var fight = json.RootElement.GetProperty("Battles")[0];
            var items = fight.GetProperty("Contributions").EnumerateArray().ToArray();
            void Check(string metric, int player, int other, int amount)
            {
                var total = items.Where(e => e.GetProperty("Metric").GetString() == metric
                    && e.GetProperty("Player").GetInt32() == player && e.GetProperty("Other").GetInt32() == other)
                    .Sum(e => e.GetProperty("Amount").GetInt32());
                if (total != amount)
                    throw new InvalidOperationException($"{metric} expected {amount} but got {total}");
            }
            Check("EnemyHpDamage", 1, 0, 11);
            Check("EnemyBlockDamage", 1, 0, 3);
            Check("EnemyFinishingHits", 1, 0, 1);
            Check("UnknownEnemyHpDamage", 0, 0, 5);
            Check("HpLost", 1, 0, 3);
            Check("BlockAbsorbed", 1, 0, 4);
            Check("AllyBlockGiven", 1, 2, 6);
            Check("AllyBlockReceived", 2, 1, 6);
            Check("UnknownBlockReceived", 1, 0, 8);
            Check("AllyCardsGenerated", 1, 2, 1);
            Check("CardResolved", 1, 0, 1);
            Check("EnemyDebuffApplied", 1, 0, 2);
            Check("HealingReceived", 2, 0, 2);
            Check("AllyHealingByAction", 1, 2, 2);
            Check("AllyEnergyByAction", 1, 2, 1);
            Check("AllyDrawByAction", 1, 2, 1);
            if (fight.GetProperty("Status").GetString() != "胜利")
                throw new InvalidOperationException("Wrong battle status");
            GD.Print("SPIRE_TEAM_SMOKE_TEST_PASS");
            game.GetTree().Quit();
        }
        catch (Exception error)
        {
            GD.PushError("SPIRE_TEAM_SMOKE_TEST_FAIL " + error);
            game.GetTree().Quit(22);
        }
    }

    private static System.Collections.Generic.IEnumerable<Label> Labels(Node root)
    {
        if (root is Label label)
            yield return label;
        foreach (Node child in root.GetChildren())
            foreach (var descendant in Labels(child))
                yield return descendant;
    }
}
