using System;
using System.Collections.Generic;
using System.Linq;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine;
using MegaCrit.Sts2.Core.ValueProps;

namespace SpireTeamContributions;

internal sealed class StunAccounting
{
    private static readonly Effect stun = new("control:STUNNED", "眩晕（按被取消的攻击意图估算）");
    private sealed record Pending(MoveState Skipped, MoveState Replacement, Portion[] Appliers);
    private readonly Dictionary<Creature, Pending> pending = new();

    internal void Applied(CombatAccounting account, Creature enemy, MoveState before, MoveState after, Mod.ActionSource source)
    {
        if (before == after || before.Id == "STUNNED" || after.Id != "STUNNED") return;
        var providers = source.Providers ?? Allocation.One(new(source.Player, source.Effect));
        var shares = providers.Select(p => new Portion(new Origin(p.Source.Player, stun, account.Enemy(enemy))
            .Through(p.Source), p.Units)).ToArray();
        if (!shares.Any(p => p.Source.Player > 0)) return;
        foreach (var p in Allocation.Split(shares, 1)) account.Ledger.Observe(p.Source with { Trigger = null }, p.Units);
        pending[enemy] = new(before, after, shares);
    }

    internal void Performed(CombatAccounting account, MonsterPerformedMoveEntry entry)
    {
        var monster = entry.Monster.Creature;
        if (!pending.Remove(monster, out var skipped) || entry.Move != skipped.Replacement || entry.Targets == null) return;
        var attacks = skipped.Skipped.Intents.OfType<AttackIntent>().ToArray();
        if (attacks.Length != 1 || attacks[0].DamageCalc == null) return;
        var attack = attacks[0];
        decimal raw = attack.DamageCalc!();
        int hits = attack.Repeats;
        foreach (var player in entry.Targets.Where(c => c.IsPlayer && c.IsAlive))
        {
            decimal modified = Hook.ModifyDamage(account.State.RunState, account.State, player, monster, raw,
                ValueProp.Move, null, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
            var preview = CreatureCmd.GetDamageResultsPreview(account.State.RunState, account.State, player,
                modified, ValueProp.Move, monster, null!);
            int hp = preview.Where(r => r.Receiver == player).Sum(r => r.UnblockedDamage);
            if (hits > 1)
            {
                int perHit = (int)modified;
                // Project a normal sequence against one shared shield. Special redirection or HP
                // protection can change between hits and cannot be replayed on the live game state.
                int single = Math.Min(player.CurrentHp, Math.Max(0, perHit - player.Block));
                if (preview.Any(r => r.Receiver != player) || hp != single) continue;
                hp = (int)Math.Clamp((long)perHit * hits - player.Block, 0, player.CurrentHp);
            }
            if (hits > 0) account.Award(Resource.AllyBlock, Mod.OwnerSlot(player), hp, skipped.Appliers);
        }
    }
}
