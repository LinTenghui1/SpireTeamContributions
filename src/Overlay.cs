using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireTeamContributions;

internal static class Overlay
{
    private static CanvasLayer? layer;
    private static PanelContainer panel = null!;
    private static OptionButton playerList = null!;
    private static OptionButton battleList = null!;
    private static ScrollContainer scroll = null!;
    private static Label body = null!;
    private static Label status = null!;
    private static string statusText = "";
    private static bool queued;

    internal static void Start()
    {
        if (layer != null && GodotObject.IsInstanceValid(layer))
            return;
        if (Mod.Report == null || NGame.Instance is not { } game)
            return;

        layer = new CanvasLayer { Name = "SpireTeamContributions", Layer = 20 };
        var root = new VBoxContainer
        {
            Name = "ContributionOverlay", MouseFilter = Control.MouseFilterEnum.Ignore,
            AnchorLeft = 1, AnchorRight = 1, OffsetLeft = -578, OffsetRight = -22, OffsetTop = 90
        };
        if (OperatingSystem.IsWindows())
        {
            root.Theme = new Theme
            {
                DefaultFont = new SystemFont { FontNames = new[] { "Microsoft YaHei UI", "Microsoft YaHei" } },
                DefaultFontSize = 18
            };
        }
        layer.AddChild(root);
        var toggle = new Button
        {
            Text = "团队贡献",
            SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd,
            FocusMode = Control.FocusModeEnum.None
        };
        root.AddChild(toggle);
        panel = new PanelContainer { Visible = false };
        root.AddChild(panel);
        var background = new StyleBoxFlat
        {
            BgColor = new Color("#171b25"),
            BorderColor = new Color("#56637c"),
            BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1, BorderWidthLeft = 1,
            CornerRadiusTopLeft = 8, CornerRadiusTopRight = 8,
            CornerRadiusBottomLeft = 8, CornerRadiusBottomRight = 8,
            ContentMarginLeft = 15, ContentMarginRight = 15, ContentMarginTop = 12, ContentMarginBottom = 12
        };
        panel.AddThemeStyleboxOverride("panel", background);
        var contents = new VBoxContainer();
        contents.AddThemeConstantOverride("separation", 8);
        panel.AddChild(contents);
        var controls = new HBoxContainer();
        contents.AddChild(controls);
        battleList = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        playerList = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        controls.AddChild(battleList);
        controls.AddChild(playerList);
        playerList.AddItem("全队总览", 0);
        foreach (var player in Mod.Report.Players)
            playerList.AddItem($"#{player.Slot} {Short(player.Name, 14)}", player.Slot);
        battleList.ItemSelected += _ => ChangeSelection();
        playerList.ItemSelected += _ => ChangeSelection();

        scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(0, 376),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        contents.AddChild(scroll);
        body = new Label
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming
        };
        body.AddThemeFontSizeOverride("font_size", 20);
        scroll.AddChild(body);

        var actions = new HBoxContainer();
        contents.AddChild(actions);
        var export = new Button { Text = "导出 JSON", FocusMode = Control.FocusModeEnum.None };
        var open = new Button { Text = "报告目录", FocusMode = Control.FocusModeEnum.None };
        actions.AddChild(export);
        actions.AddChild(open);
        export.Pressed += () => SetStatus(Mod.Export());
        open.Pressed += Mod.OpenReports;
        status = new Label
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            Text = statusText
        };
        status.AddThemeFontSizeOverride("font_size", 14);
        actions.AddChild(status);

        toggle.Pressed += () => Mod.Guard(() =>
        {
            panel.Visible = !panel.Visible;
            if (panel.Visible)
            {
                scroll.CustomMinimumSize = new Vector2(0, Math.Clamp(root.GetViewportRect().Size.Y - 260, 160, 435));
                Draw();
            }
        });
        game.AddChild(layer);
    }

    private static void ChangeSelection()
    {
        scroll.ScrollVertical = 0;
        Mod.Guard(Draw);
    }

    internal static void Refresh()
    {
        Start();
        if (layer == null || !panel.Visible || queued)
            return;
        queued = true;
        Callable.From(() =>
        {
            queued = false;
            Mod.Guard(Draw);
        }).CallDeferred();
    }

    internal static void SetStatus(string message)
    {
        statusText = message;
        if (layer != null && GodotObject.IsInstanceValid(layer))
            status.Text = message;
    }

    internal static void Hide()
    {
        if (layer != null && GodotObject.IsInstanceValid(layer))
        {
            layer.Hide();
            layer.QueueFree();
        }
        layer = null;
        statusText = "";
    }

    private static void Draw()
    {
        if (layer == null || !panel.Visible || Mod.Report is not { } report)
            return;
        int selectedBattle = battleList.Selected;
        if (battleList.ItemCount != report.Battles.Count + 2)
        {
            battleList.Clear();
            battleList.AddItem("最近一战");
            battleList.AddItem("本次冒险累计");
            foreach (var fight in report.Battles)
                battleList.AddItem($"第 {fight.Floor} 层 · 战斗 {fight.Number}");
            battleList.Select(Math.Clamp(selectedBattle, 0, battleList.ItemCount - 1));
        }
        var chosen = battleList.Selected switch
        {
            0 => Mod.Latest,
            >= 2 => report.Battles[battleList.Selected - 2],
            _ => null
        };
        IReadOnlyCollection<Battle> battles = chosen == null ? report.Battles : new[] { chosen };
        var contributions = battles.SelectMany(fight => fight.Contributions).ToArray();
        bool cumulative = battleList.Selected == 1;
        var resources = battles.SelectMany(fight => fight.Scoring.Entries)
            .Concat(cumulative ? report.BetweenBattles.Entries : Array.Empty<ResourceEntry>()).ToArray();
        var lines = new List<string>();
        if (chosen != null)
            lines.Add($"第 {chosen.Floor} 层　{chosen.Status}　{chosen.Rounds} 回合");
        else
            lines.Add($"本次冒险已记录 {battles.Count} 场战斗");
        var supplies = report.PotionsSupplied.Where(s => cumulative || (chosen != null && s.Battle == chosen.Number)).ToArray();
        if (battles.Count == 0 && resources.Length == 0 && supplies.Length == 0)
        {
            lines.Add("等待第一场联机战斗。");
        }
        else if (playerList.Selected == 0)
        {
            foreach (var player in report.Players)
            {
                lines.Add("");
                var score = Score.From(resources.Where(e => e.Source.Player == player.Slot), report.Weights);
                lines.Add($"#{player.Slot} {player.Name} · {player.Character}　贡献 {Number(score.Total)}");
                lines.Add(ResourceLine(score));
                decimal Sum(Metric metric) =>
                    contributions.Where(item => item.Player == player.Slot && item.Metric == metric).Sum(item => item.Amount);
                lines.Add($"打敌格挡 {Number(Sum(Metric.EnemyBlockDamage))}　出牌 {Number(Sum(Metric.CardResolved))}");
            }
            decimal unknown = resources.Where(e => e.Source.Player == 0 && e.Resource == Resource.Damage).Sum(e => e.Amount);
            if (unknown > 0)
            {
                lines.Add("");
                lines.Add($"未归属的敌方生命伤害 {Number(unknown)}");
            }
            lines.Add("");
            lines.Add($"每点资源分值　伤害 1 · 格挡 1.2 · 回血 {Number(report.Weights.Healing)} · 能量 3 · 抽牌 3");
        }
        else
        {
            var player = report.Players[playerList.Selected - 1];
            lines.Add($"#{player.Slot} {player.Name} · {player.Character}");
            var scored = resources.Where(e => e.Source.Player == player.Slot).ToArray();
            var score = Score.From(scored, report.Weights);
            lines.Add($"团队贡献　{Number(score.Total)}");
            lines.Add(ResourceLine(score));
            var statuses = battles.SelectMany(b => b.Scoring.EnemyStatuses.Select(s => (b.Number, s)))
                .Where(row => row.s.Application.Source.Player == player.Slot).ToList();
            if (statuses.Count > 0) lines.Add("\n施加到敌人的状态");
            foreach (var row in statuses)
            {
                var application = row.s.Application;
                var origin = application.Source;
                lines.Add($"战斗 {row.Number} · {origin.Enemy!.Name} #{origin.Enemy.Number} · {origin.Effect.Name}");
                lines.Add($"　施加 {application.Applications} 次（+{Number(application.Added)} / −{Number(application.Removed)}）　贡献 {Number(row.s.Components.Total)}");
                if (row.s.Components != new Score(0, 0, 0, 0, 0, 0)) lines.Add("　" + ResourceLine(row.s.Components));
            }
            if (scored.Length > 0) lines.Add("\n计分明细");
            foreach (var group in scored.GroupBy(e => (e.Resource, Name: e.Source.DisplayName(), e.Beneficiary, e.IsDamageAssist))
                         .OrderBy(g => g.Key.Resource).ThenByDescending(g => g.Sum(e => e.Amount)))
            {
                string to = group.Key.Beneficiary == 0 ? "" : $" → #{group.Key.Beneficiary}";
                string label = group.Key.IsDamageAssist ? "增伤助攻" : ResourceName(group.Key.Resource);
                lines.Add($"　{label} · {group.Key.Name}{to}　{Number(group.Sum(e => e.Amount))}");
            }
            foreach (var group in supplies.Where(s => s.Provider == player.Slot)
                .GroupBy(s => (s.Recipient, s.Potion)))
                lines.Add($"给 #{group.Key.Recipient} 生成药水 · {group.Key.Potion.Name} × {group.Count()}");
            lines.Add("\n战斗记录");
            var metrics = contributions.Where(item => item.Player == player.Slot)
                .GroupBy(item => item.Metric).OrderBy(group => group.Key);
            foreach (var group in metrics)
            {
                lines.Add("");
                lines.Add($"{Title(group.Key)}　{Number(group.Sum(item => item.Amount))}");
                foreach (var detail in group.GroupBy(item => (item.Effect, item.Other))
                             .OrderByDescending(items => items.Sum(item => item.Amount)))
                {
                    var other = report.Players.FirstOrDefault(p => p.Slot == detail.Key.Other);
                    string recipient = other == null ? "" : $" · #{other.Slot} {other.Name}";
                    lines.Add($"　{detail.Key.Effect.Name}{recipient}　{Number(detail.Sum(item => item.Amount))}（{detail.Sum(item => item.Events)} 次）");
                }
            }
        }
        body.Text = string.Join("\n", lines);
    }

    private static string Short(string text, int count) =>
        text.Length <= count ? text : text[..count] + "…";

    private static string Number(decimal amount) => amount.ToString("0.##", CultureInfo.InvariantCulture);
    private static string ResourceLine(Score s) =>
        $"实际伤害 {Number(s.DirectDamage)}　增伤助攻 {Number(s.DamageAssists)}\n队友挡伤 {Number(s.AllyBlock)}　回血 {Number(s.AllyHealing)}　回能 {Number(s.AllyEnergy)}　抽牌 {Number(s.AllyDraw)}";
    private static string ResourceName(Resource r) => r switch
    {
        Resource.Damage => "伤害", Resource.AllyBlock => "队友挡伤", Resource.AllyHealing => "队友回血",
        Resource.AllyEnergy => "队友回能", _ => "队友抽牌"
    };

    private static string Title(Metric metric) => metric switch
    {
        Metric.EnemyHpDamage => "有效伤害",
        Metric.EnemyBlockDamage => "打掉的敌方格挡",
        Metric.EnemyFinishingHits => "打至零血次数",
        Metric.HpLost => "自身失血",
        Metric.PetHpLost => "召唤物失血",
        Metric.BlockAbsorbed => "自身格挡吸收",
        Metric.SelfBlock => "给自己格挡",
        Metric.AllyBlockGiven => "给队友格挡",
        Metric.AllyBlockReceived => "收到队友格挡",
        Metric.UnknownBlockReceived => "收到格挡（来源未归属）",
        Metric.HealingReceived => "实际收到的治疗",
        Metric.AllyHealingByAction => "行动期间队友治疗",
        Metric.AllyEnergyByAction => "行动期间队友获得能量",
        Metric.AllyDrawByAction => "行动期间队友额外抽牌",
        Metric.AllyBuffApplied => "给队友增益层数",
        Metric.EnemyDebuffApplied => "施加敌方减益层数",
        Metric.SelfBuffApplied => "给自己增益层数",
        Metric.AllyCardsGenerated => "为队友生成牌",
        Metric.CardResolved => "牌结算次数",
        Metric.PotionUsed => "使用药水",
        Metric.AllyHpLostToPotion => "药水造成的队友实际失血",
        _ => metric.ToString()
    };
}
