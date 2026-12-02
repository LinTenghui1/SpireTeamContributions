using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Extensions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using MegaCrit.Sts2.Core.Unlocks;
using MegaCrit.Sts2.Core.ValueProps;

[ModInitializer(nameof(Initialize))]
public static class ScoringFixture
{
    public static void Initialize() => Callable.From(() => _ = Exercise()).CallDeferred();
    private static async Task Exercise()
    {
        var game = NGame.Instance!;
        try
        {
            await game.GameStartupComplete;
            TestMode.IsOn = true;
            string dir = Path.Combine(OS.GetUserDataDir(), "spire-team-contributions");
            var existing = Directory.Exists(dir) ? Directory.GetFiles(dir, "team-*.json") : Array.Empty<string>();
            var a = Player.CreateForNewRun<Ironclad>(UnlockState.all, 1);
            var b = Player.CreateForNewRun<Silent>(UnlockState.all, 2);
            var c = Player.CreateForNewRun<Ironclad>(UnlockState.all, 3);
            var state = RunState.CreateForTest(new[] { a, b, c }, seed: "SCORE3");
            RunManager.Instance.SetUpTest(state, new NetSingleplayerGameService());
            RunManager.Instance.Launch();
            var ctx = new ThrowingPlayerChoiceContext();
            async Task Use<T>(Player user, Creature? target) where T : PotionModel
            {
                var item = ModelDb.Potion<T>().ToMutable();
                if (!user.AddPotionInternal(item, silent: true).success) throw new InvalidOperationException("Test inventory full");
                if (!item.IsValidTarget(target)) throw new InvalidOperationException("Invalid target for " + item.Id.Entry);
                await item.OnUseWrapper(ctx, target);
            }
            c.Creature.SetCurrentHpInternal(c.Creature.MaxHp - 3);
            await Use<BloodPotion>(a, c.Creature);
            using (var world = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(dir, "team-*.json").Except(existing).Single())))
            {
                var rows = world.RootElement.GetProperty("BetweenBattles").GetProperty("Entries");
                if (rows.GetArrayLength() != 1 || rows[0].GetProperty("Amount").GetDecimal() != 3 ||
                    rows[0].GetProperty("Beneficiary").GetInt32() != 3 || rows[0].GetProperty("Source").GetProperty("Player").GetInt32() != 1)
                    throw new InvalidOperationException("Between-battle potion healing was lost or credited to the recipient");
            }
            var combat = new CombatState(runState: state);
            foreach (var p in new[] { a, b, c }) combat.AddPlayer(p);
            Creature Dummy()
            {
                var dummy = new Creature(ModelDb.Monster<BigDummy>().ToMutable(), CombatSide.Enemy, null);
                AccessTools.Method(typeof(CombatState), "AttachCreature").Invoke(combat, new object[] { dummy });
                combat.AddCreature(dummy);
                return dummy;
            }
            var enemy = Dummy();
            var other = Dummy();
            var manager = CombatManager.Instance;
            manager.SetUpCombat(combat);
            var turn = AccessTools.Field(typeof(CombatManager), "_turnState").GetValue(manager)!;
            AccessTools.Property(turn.GetType(), "IsInProgress").SetValue(turn, true);
            var props = ValueProp.Move | ValueProp.SkipHurtAnim;
            var card = combat.CreateCard(c.Character.StartingDeck.First(), c);
            var support = combat.CreateCard(a.Character.StartingDeck.First(), a);
            var play = new CardPlay { Card = support, Player = a, Target = c.Creature, ResultPile = PileType.Discard,
                Resources = default!, IsAutoPlay = false, PlayIndex = 0, PlayCount = 1 };
            var mod = AccessTools.TypeByName("SpireTeamContributions.Mod");
            JsonElement ReadFight()
            {
                AccessTools.Method(mod, "Export").Invoke(null, null);
                using var json = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(dir, "team-*.json").Except(existing).Single()));
                return json.RootElement.GetProperty("Battles")[0].GetProperty("Scoring").Clone();
            }
            void Check(int slot, string name, decimal expected)
            {
                var actual = ReadFight().GetProperty("Players").EnumerateArray().Single(x => x.GetProperty("Player").GetInt32() == slot)
                    .GetProperty("Components").GetProperty(name).GetDecimal();
                if (Math.Abs(actual - expected) > 0.00000001m)
                    throw new InvalidOperationException($"Player {slot} {name}: expected {expected}, got {actual}");
            }
            async Task Strike(Creature target, int value, Creature attacker, CardModel? source = null)
                => await CreatureCmd.Damage(ctx, target, value, props, attacker, source, null);

            await PowerCmd.Apply<VulnerablePower>(ctx, enemy, 1, a.Creature, null);
            await PowerCmd.Apply<VulnerablePower>(ctx, enemy, 1, b.Creature, null);
            Check(1, "Damage", 0);
            await Strike(enemy, 6, c.Creature, card);
            Check(3, "DirectDamage", 9);
            Check(1, "DamageAssists", 1.5m);
            Check(2, "DamageAssists", 1.5m);
            await PowerCmd.Remove(enemy.GetPower<VulnerablePower>());
            await Strike(enemy, 6, c.Creature, card);
            Check(3, "DirectDamage", 15);
            Check(1, "DamageAssists", 1.5m);

            await PowerCmd.Apply<WeakPower>(ctx, enemy, 1, a.Creature, null);
            await PowerCmd.Apply<WeakPower>(ctx, enemy, 1, b.Creature, null);
            await Strike(c.Creature, 20, enemy);
            Check(1, "AllyBlock", 2.5m);
            Check(2, "AllyBlock", 2.5m);
            await Strike(a.Creature, 20, enemy);
            Check(1, "AllyBlock", 2.5m);
            Check(2, "AllyBlock", 5m);
            await PowerCmd.Apply<StrengthPower>(ctx, enemy, -4, a.Creature, null);
            await Strike(c.Creature, 16, enemy);
            Check(1, "AllyBlock", 7.75m);
            Check(2, "AllyBlock", 6.75m);
            await PowerCmd.Remove(enemy.GetPower<WeakPower>());
            await PowerCmd.Remove(enemy.GetPower<StrengthPower>());

            await CreatureCmd.GainBlock(c.Creature, 8, ValueProp.Unpowered, play);
            Check(1, "AllyBlock", 7.75m);
            await Strike(c.Creature, 5, enemy);
            Check(1, "AllyBlock", 12.75m);
            await PowerCmd.Apply<WeakPower>(ctx, enemy, 1, a.Creature, null);
            await Strike(c.Creature, 3, enemy); // remaining shield absorbs with and without Weak
            Check(1, "AllyBlock", 14.75m);
            await PowerCmd.Remove(enemy.GetPower<WeakPower>());
            await PowerCmd.Apply<PoisonPower>(ctx, enemy, 2, a.Creature, null);
            await PowerCmd.Apply<PoisonPower>(ctx, enemy, 4, b.Creature, null);
            await enemy.GetPower<PoisonPower>()!.Trigger();
            Check(1, "DirectDamage", 2);
            Check(2, "DirectDamage", 4);

            var scope = new object?[] { support, c.Creature, null };
            AccessTools.Method(mod, "BeginCard").Invoke(null, scope);
            c.Creature.SetCurrentHpInternal(c.Creature.MaxHp - 2);
            c.Creature.HealInternal(8);
            c.PlayerCombatState!.GainEnergy(1);
            manager.History.CardDrawn(combat, card, fromHandDraw: false);
            manager.History.CardDrawn(combat, card, fromHandDraw: true);
            AccessTools.Method(mod, "RestoreAction").Invoke(null, new[] { scope[2] });
            Check(1, "AllyHealing", 2);
            Check(1, "AllyEnergy", 1);
            Check(1, "AllyDraw", 1);
            Check(1, "Total", 3.5m + 14.75m * 1.2m + 2m * 1.2m + 6m);

            await PowerCmd.Apply<VulnerablePower>(ctx, other, 1, a.Creature, null);
            other.SetCurrentHpInternal(2);
            await Strike(other, 6, c.Creature, card);
            Check(3, "DirectDamage", 17);
            Check(1, "DamageAssists", 1.5m);
            var statuses = ReadFight().GetProperty("EnemyStatuses").EnumerateArray().ToArray();
            if (!statuses.Any(s => s.GetProperty("Application").GetProperty("Source").GetProperty("Enemy").GetProperty("Number").GetInt32() == 2
                && s.GetProperty("Components").GetProperty("Total").GetDecimal() == 0))
                throw new InvalidOperationException("Missing zero-result status for the second monster");
            CardPlay Play(CardModel source, Creature target, int index = 0) => new() {
                Card = source, Player = c, Target = target, ResultPile = PileType.Discard, Resources = default!,
                IsAutoPlay = false, PlayIndex = index, PlayCount = index + 1
            };
            async Task Hit(CardPlay p, decimal amount)
                => await CreatureCmd.Damage(ctx, p.Target!, amount, props, c.Creature, p.Card, p);
            Creature fresh = Dummy();
            await PowerCmd.Apply<VulnerablePower>(ctx, fresh, 2, a.Creature, null);
            var bully = combat.CreateCard(ModelDb.Card<Bully>(), c);
            PileType.Play.GetPile(c).AddInternal(bully);
            await Hit(Play(bully, fresh), bully.DynamicVars.CalculatedDamage.Calculate(fresh));
            Check(3, "DirectDamage", 29);  // (4 + 2 * 2) * 1.5
            Check(1, "DamageAssists", 9.5m);
            var dismantle = Play(combat.CreateCard(ModelDb.Card<Dismantle>(), c), fresh);
            await Hit(dismantle, 8);
            await Hit(dismantle, 8);
            Check(3, "DirectDamage", 53);
            Check(1, "DamageAssists", 25.5m); // 24 actual vs 8 without Vulnerable
            await PowerCmd.Remove(fresh.GetPower<VulnerablePower>());
            await PowerCmd.Apply<DoomPower>(ctx, fresh, 4, b.Creature, null);
            var timesUp = combat.CreateCard(ModelDb.Card<TimesUp>(), c);
            PileType.Play.GetPile(c).AddInternal(timesUp);
            await Hit(Play(timesUp, fresh), timesUp.DynamicVars.CalculatedDamage.Calculate(fresh));
            Check(3, "DirectDamage", 57);
            Check(2, "DamageAssists", 5.5m);
            fresh.SetCurrentHpInternal(3);
            await DoomPower.DoomKill(new[] { fresh });
            Check(2, "DirectDamage", 7);

            var shieldBefore = c.Creature.Block;
            var temp = await PowerCmd.Apply<PiercingWailPower>(ctx, enemy, 2, a.Creature, null);
            await PowerCmd.Apply<PiercingWailPower>(ctx, enemy, 2, b.Creature, null);
            await Strike(c.Creature, 10, enemy);
            Check(1, "AllyBlock", 16.75m + shieldBefore);
            Check(2, "AllyBlock", 8.75m);
            await temp!.AfterSideTurnEnd(ctx, CombatSide.Enemy, new[] { enemy });
            await Strike(c.Creature, 10, enemy);
            Check(2, "AllyBlock", 8.75m);

            // The native Stun command substitutes STUNNED only if the current move can transition.
            if (enemy.Monster!.MoveStateMachine == null) enemy.Monster.SetUpForCombat();
            var attackMove = new MoveState("FIXTURE_ATTACK", _ => Task.CompletedTask, new SingleAttackIntent(7));
            enemy.Monster.SetMoveImmediate(attackMove, true);
            var stunScope = new object?[] { support, enemy, null };
            AccessTools.Method(mod, "BeginCard").Invoke(null, stunScope);
            await CreatureCmd.Stun(enemy, "FIXTURE_ATTACK");
            AccessTools.Method(mod, "RestoreAction").Invoke(null, new[] { stunScope[2] });
            Check(1, "AllyBlock", 16.75m + shieldBefore);
            manager.History.MonsterPerformedMove(combat, enemy.Monster, enemy.Monster.NextMove, new[] { a.Creature, b.Creature, c.Creature });
            Check(1, "AllyBlock", 30.75m + shieldBefore);
            var later = Dummy();
            await PowerCmd.Apply<VulnerablePower>(ctx, later, 1, a.Creature, null);
            await PowerCmd.Apply<VulnerablePower>(ctx, later, 2, b.Creature, null);
            await PowerCmd.Apply<VulnerablePower>(ctx, later, 1, b.Creature, null);
            await Strike(later, 6, c.Creature, card);
            Check(1, "DamageAssists", 27);
            Check(2, "DamageAssists", 7);
            await PowerCmd.Decrement(later.GetPower<VulnerablePower>()!);
            await PowerCmd.Decrement(later.GetPower<VulnerablePower>()!);
            await Strike(later, 6, c.Creature, card);
            await Strike(later, 6, b.Creature); // same player supplies the status and the attack
            Check(1, "DamageAssists", 27);
            Check(2, "DamageAssists", 13);
            Check(2, "DirectDamage", 16);
            await PowerCmd.Remove(later.GetPower<VulnerablePower>());
            var tag = await PowerCmd.Apply<TagTeamPower>(ctx, later, 1, a.Creature, null);
            var strike = dismantle.Card;
            int count = Hook.ModifyCardPlayCount(combat, strike, 1, later, out _);
            if (count != 2) throw new InvalidOperationException("Tag Team did not add the replay");
            await tag!.AfterModifyingCardPlayCount(strike);
            await Hit(Play(strike, later), 6);
            await Hit(Play(strike, later, 1), 6);
            Check(1, "DamageAssists", 33);
            Check(3, "DirectDamage", 87);

            var oblivion = await PowerCmd.Apply<OblivionPower>(ctx, later, 2, a.Creature, null);
            await oblivion!.BeforeCardPlayed(play);
            await oblivion.AfterCardPlayed(ctx, play);
            later.SetCurrentHpInternal(2);
            await DoomPower.DoomKill(new[] { later });
            Check(1, "DirectDamage", 4);
            var statusRows = ReadFight().GetProperty("EnemyStatuses").EnumerateArray().ToArray();
            foreach (string id in new[] { "power:OBLIVION_POWER", "power:DOOM_POWER" })
            {
                var row = statusRows.Single(s => s.GetProperty("Application").GetProperty("Source").GetProperty("Effect").GetProperty("Id").GetString() == id
                    && s.GetProperty("Application").GetProperty("Source").GetProperty("Player").GetInt32() == 1);
                if (row.GetProperty("Components").GetProperty("DirectDamage").GetDecimal() != 2)
                    throw new InvalidOperationException("Missing derived status attribution for " + id);
            }
            await PowerCmd.Apply<ClarityPower>(ctx, c.Creature, 1, b.Creature, null);
            if (Hook.ModifyHandDraw(combat, c, 5, out _) != 6) throw new InvalidOperationException("Clarity did not raise turn draw");
            for (int i = 0; i < 5; i++) manager.History.CardDrawn(combat, card, fromHandDraw: true);
            Check(2, "AllyDraw", 0);
            manager.History.CardDrawn(combat, card, fromHandDraw: true);
            Check(2, "AllyDraw", 1);

            decimal Current(int slot, string resource) => ReadFight().GetProperty("Players").EnumerateArray()
                .Single(e => e.GetProperty("Player").GetInt32() == slot).GetProperty("Components").GetProperty(resource).GetDecimal();
            async Task Gain(int slot, string resource, decimal expected, Func<Task> perform)
            {
                decimal before = Current(slot, resource);
                await perform();
                Check(slot, resource, before + expected);
            }
            var potionDummy = Dummy();
            await Use<VulnerablePotion>(a, potionDummy);
            var priorA = Current(1, "DamageAssists");
            await Gain(2, "DirectDamage", 20, () => Use<FirePotion>(b, potionDummy));
            Check(1, "DamageAssists", priorA); // Fire Potion uses unpowered damage.
            await Gain(1, "DamageAssists", 3, () => Strike(potionDummy, 6, c.Creature, card));
            await PowerCmd.Remove(potionDummy.GetPower<VulnerablePower>());
            bool HasSource(string id, string resource, decimal amount) =>
                ReadFight().GetProperty("Entries").EnumerateArray().Any(e =>
                    e.GetProperty("Resource").GetString() == resource && e.GetProperty("Amount").GetDecimal() == amount &&
                    e.GetProperty("Source").GetRawText().Contains(id, StringComparison.Ordinal));
            if (!HasSource("potion:FIRE_POTION", "Damage", 20) || !HasSource("potion:VULNERABLE_POTION", "Damage", 3))
                throw new InvalidOperationException("Missing potion provenance for direct damage or an assist");

            await Gain(1, "AllyEnergy", 2, () => Use<EnergyPotion>(a, c.Creature));
            await Gain(1, "AllyEnergy", 0, () => Use<EnergyPotion>(a, a.Creature));
            for (int i = 0; i < 4; i++) PileType.Draw.GetPile(c).AddInternal(combat.CreateCard(c.Character.StartingDeck.First(), c));
            await Gain(1, "AllyDraw", 3, () => Use<SwiftPotion>(a, c.Creature));
            while (PileType.Hand.GetPile(c).Cards.Count < CardPile.MaxCardsInHand)
                PileType.Hand.GetPile(c).AddInternal(combat.CreateCard(c.Character.StartingDeck.First(), c));
            await Gain(1, "AllyDraw", 0, () => Use<SwiftPotion>(a, c.Creature));
            c.Creature.SetCurrentHpInternal(c.Creature.MaxHp - 2);
            await Gain(1, "AllyHealing", 2, () => Use<BloodPotion>(a, c.Creature));
            await Gain(1, "AllyHealing", 0, () => Use<BloodPotion>(a, c.Creature));
            await Use<RegenPotion>(a, c.Creature);
            c.Creature.SetCurrentHpInternal(c.Creature.MaxHp - 2);
            await Gain(1, "AllyHealing", 2, () => c.Creature.GetPower<RegenPower>()!.BeforeSideTurnEndEarly(ctx, CombatSide.Player, new[] { c.Creature }));
            if (!HasSource("potion:REGEN_POTION", "AllyHealing", 2)) throw new InvalidOperationException("Lost regeneration potion");
            await Gain(1, "AllyBlock", 0, () => Use<BlockPotion>(a, c.Creature));
            await Gain(1, "AllyBlock", 5, () => Strike(c.Creature, 5, potionDummy));
            await Gain(1, "AllyBlock", 7, () => Strike(c.Creature, 7, potionDummy));
            await Use<LuckyTonic>(a, c.Creature);
            await Gain(1, "AllyBlock", 10, () => Strike(c.Creature, 10, potionDummy));
            await PowerCmd.Remove(c.Creature.GetPower<BufferPower>());
            await Use<GhostInAJar>(b, c.Creature);
            await Gain(2, "AllyBlock", 9, () => Strike(c.Creature, 10, potionDummy));
            await PowerCmd.Remove(c.Creature.GetPower<IntangiblePower>());
            await Use<Duplicator>(a, c.Creature);
            var copyCard = combat.CreateCard(c.Character.StartingDeck.First(), c);
            if (Hook.ModifyCardPlayCount(combat, copyCard, 1, potionDummy, out _) != 2) throw new InvalidOperationException("No potion replay");
            await c.Creature.GetPower<DuplicationPower>()!.AfterModifyingCardPlayCount(copyCard);
            await Gain(1, "DamageAssists", 6, () => Hit(Play(copyCard, potionDummy, 1), 6));
            await Use<DexterityPotion>(a, c.Creature);
            int dex = c.Creature.GetPowerAmount<DexterityPower>();
            if (dex <= 0) throw new InvalidOperationException("Dexterity potion gave no dexterity");
            await CreatureCmd.GainBlock(c.Creature, 5, ValueProp.Move, Play(copyCard, c.Creature));
            if (c.Creature.Block != 5 + dex) throw new InvalidOperationException("Wrong native shield size");
            await Gain(1, "AllyBlock", dex, () => Strike(c.Creature, 5 + dex, potionDummy));
            if (!HasSource("potion:DEXTERITY_POTION", "AllyBlock", dex)) throw new InvalidOperationException("Missing dexterity potion");
            await Use<ShipInABottle>(a, c.Creature);
            await Gain(1, "AllyBlock", 10, () => Strike(c.Creature, 10, potionDummy));
            await c.Creature.GetPower<BlockNextTurnPower>()!.AfterBlockCleared(c.Creature);
            await Gain(1, "AllyBlock", 6, () => Strike(c.Creature, 6, potionDummy));
            c.Creature.LoseBlockInternal(c.Creature.Block);
            await Use<PoisonPotion>(b, potionDummy);
            var poison = potionDummy.GetPower<PoisonPower>()!;
            await Gain(2, "DirectDamage", poison.Amount, () => poison.Trigger());
            if (!HasSource("potion:POISON_POTION", "Damage", poison.Amount + 1)) throw new InvalidOperationException("Missing poison potion");

            var strikeForB = b.Character.StartingDeck.First(x => x.Id.Entry.Contains("STRIKE", StringComparison.Ordinal));
            for (int i = 0; i < 3; i++) PileType.Draw.GetPile(b).AddInternal(combat.CreateCard(strikeForB, b));
            decimal attacksBefore = Current(2, "DirectDamage"), assistsBefore = Current(1, "DamageAssists");
            await Use<DistilledChaos>(a, b.Creature);
            decimal autoplay = Current(2, "DirectDamage") - attacksBefore;
            if (autoplay <= 0) throw new InvalidOperationException("Distilled Chaos did not perform the prepared attacks");
            Check(1, "DamageAssists", assistsBefore + autoplay);
            var freeSlots = b.PotionSlots.Count(p => p == null);
            if (freeSlots < 1) throw new InvalidOperationException("Expected inventory space");
            await Gain(1, "Total", 0, () => Use<EntropicBrew>(a, b.Creature));
            await Gain(1, "Total", 0, () => Use<EntropicBrew>(a, b.Creature)); // full belt
            AccessTools.Method(mod, "Export").Invoke(null, null);
            using (var supplies = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(dir, "team-*.json").Except(existing).Single())))
            {
                var donated = supplies.RootElement.GetProperty("PotionsSupplied");
                if (donated.GetArrayLength() != freeSlots || donated.EnumerateArray().Any(p =>
                    p.GetProperty("Provider").GetInt32() != 1 || p.GetProperty("Recipient").GetInt32() != 2))
                    throw new InvalidOperationException("Potion supply audit disagrees with the recipient's inventory");
            }
            foreach (var p in new[] { a, b, c }) p.Creature.SetCurrentHpInternal(p.Creature.MaxHp);
            int initialHp = c.Creature.CurrentHp;
            await Use<FoulPotion>(a, null);
            var friendly = initialHp - c.Creature.CurrentHp;
            AccessTools.Method(mod, "Export").Invoke(null, null);
            using (var report = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(dir, "team-*.json").Except(existing).Single())))
            {
                var raw = report.RootElement.GetProperty("Battles")[0].GetProperty("Contributions").EnumerateArray();
                if (friendly <= 0 || !raw.Any(e => e.GetProperty("Metric").GetString() == "AllyHpLostToPotion" &&
                    e.GetProperty("Player").GetInt32() == 1 && e.GetProperty("Other").GetInt32() == 3 &&
                    e.GetProperty("Amount").GetDecimal() == friendly))
                    throw new InvalidOperationException("Missing actual potion friendly fire");
            }
            GD.Print("SPIRE_TEAM_SMOKE_TEST_PASS three-player scoring and real potions: map healing, self/ally energy, capped healing, hand limit, Fire/Vulnerable, shields, regen, Buffer, Intangible, Duplication, Dexterity, Ship in a Bottle, Poison, Distilled Chaos, potion supply and friendly fire");
            game.GetTree().Quit();
        }
        catch (Exception error)
        {
            GD.PushError("SPIRE_TEAM_SMOKE_TEST_FAIL " + error);
            game.GetTree().Quit(22);
        }
    }
}
