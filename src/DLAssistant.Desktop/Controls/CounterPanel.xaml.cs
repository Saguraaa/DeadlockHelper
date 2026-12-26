using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DLAssistant.Core.Counters;
using DLAssistant.Desktop.Overlay;

namespace DLAssistant.Desktop.Controls;

public partial class CounterPanel : UserControl
{
    private sealed record ScopeEntry(int Id, string Name)
    {
        public BitmapSource? Icon => CounterCard.Portrait(Id);
        public Visibility ShowIcon => Id == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed record Choice(CounterHero? Hero, ShopItem? Item, bool Pair, string Detail,
                                 string Label, Brush Tint, bool Active)
    {
        public string Name => Hero?.Name ?? Item!.Name;
        public string English => Hero?.English ?? Item!.English;
        public BitmapSource? Icon => Hero != null ? CounterCard.Portrait(Hero.Id) : CounterCard.ItemIcon(Name);
        public Visibility ShowCheck => Pair ? Visibility.Visible : Visibility.Collapsed;
        public bool Contains(string search) => Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            English.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            (Item != null && Category(Item).Contains(search, StringComparison.OrdinalIgnoreCase));
    }

    private readonly string path;
    private CounterRules draft;
    private bool updating;
    private bool dirty;
    private bool resetting;
    private int enemy = 6;
    private string item = "";
    private readonly RadioButton[] ranks;
    private int Self => Scope.SelectedValue is int id ? id : 0;
    private bool ByEnemy => HeroMode.IsChecked == true;
    private CounterRule? Rule => draft.Resolve(Self, enemy, item);
    public CounterRules Saved { get; private set; }
    public bool ReadOnly { get; }

    public CounterPanel(string path)
    {
        InitializeComponent();
        this.path = path;
        try { Saved = CounterRules.Load(path); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Saved = new CounterRules();
            ReadOnly = true;
            ShowError("无法读取反制配置，当前只读。原文件已保留。" + ex.Message);
        }
        draft = Saved.Clone();
        ranks = [Required, Recommended, Backup, Disabled];
        Totals.Text = $"{CounterCatalog.Heroes.Count} 名英雄  ·  {CounterCatalog.Items.Count} 件装备";
        Scope.ItemsSource = CounterCatalog.Heroes.Select(h => new ScopeEntry(h.Id, h.Name))
            .Prepend(new ScopeEntry(0, "全局通用")).ToArray();
        Scope.SelectedIndex = 0;
        Scope.SelectionChanged += (_, _) => UpdateLists(true);
        LeftSearch.TextChanged += (_, _) => UpdateLists(true);
        RightSearch.TextChanged += (_, _) => UpdateLists(false);
        Primary.SelectionChanged += (_, _) =>
        {
            if (updating || Primary.SelectedItem is not Choice choice) return;
            Remember(choice);
            if (ByEnemy) item = ""; else enemy = 0;
            UpdateLists(false);
        };
        Matches.SelectionChanged += (_, _) =>
        {
            if (updating || Matches.SelectedItem is not Choice choice) return;
            Remember(choice);
            FillEditor();
        };
        Reason.TextChanged += (_, _) =>
        {
            Count.Text = $"{Reason.Text.Length} / 14";
            if (updating || ReadOnly || Rule is not { } rule) return;
            Change(rule.Priority, Reason.Text, refresh: false);
        };
        UpdateLists(true);
    }

    private static string Category(ShopItem i) => i.Asset.Split('/')[0] switch
    {
        "spirit" => "元灵", "vitality" => "活力", "weapon" => "武器", _ => "装备"
    };

    private void Remember(Choice entry)
    {
        if (entry.Hero != null) enemy = entry.Hero.Id;
        else item = entry.Item!.Id;
    }

    private void DirectionClick(object sender, RoutedEventArgs e)
    {
        updating = true;
        LeftSearch.Clear();
        RightSearch.Clear();
        OnlyActive.IsChecked = false;
        updating = false;
        UpdateLists(true);
    }

    private Brush ColorOf(string key) => (Brush)FindResource(key);

    private Choice Describe(CounterHero? hero, ShopItem? shop, bool pair)
    {
        string detail = hero?.English ?? $"{Category(shop!)}  ·  {shop!.Tier} 级";
        if (!pair)
        {
            int count = hero != null
                ? CounterCatalog.Items.Count(i => Enabled(draft.Resolve(Self, hero.Id, i.Id)))
                : CounterCatalog.Heroes.Count(h => h.Id != Self && Enabled(draft.Resolve(Self, h.Id, shop!.Id)));
            return new(hero, shop, false, detail, count > 0 ? count.ToString() : "", ColorOf("Sub"), false);
        }
        var rule = draft.Resolve(Self, hero?.Id ?? enemy, shop?.Id ?? item);
        var (label, color) = rule?.Priority switch
        {
            RulePriority.Required => ("必选", "Gold"),
            RulePriority.Recommended => ("推荐", "Teal"),
            RulePriority.Backup => ("备选", "Sub"),
            RulePriority.Disabled => ("禁用", "Hot"),
            _ => ("", "Sub")
        };
        if (rule != null) detail += "  ·  " + SourceName(rule.SelfId);
        return new(hero, shop, true, detail, label, ColorOf(color), Enabled(rule));
    }

    private static bool Enabled(CounterRule? rule) => rule is { Priority: not RulePriority.Disabled };

    private static string SourceName(int source) => source switch
    {
        -1 => "内置", 0 => "全局", _ => "个人"
    };

    private Choice[] Options(bool heroes, bool pair, string search)
    {
        var entries = heroes
            ? CounterCatalog.Heroes.Where(h => h.Id != Self).Select(h => Describe(h, null, pair))
            : CounterCatalog.Items.Select(i => Describe(null, i, pair));
        var filter = search.Trim();
        return entries.Where(c => c.Contains(filter) && (!pair || OnlyActive.IsChecked != true || c.Active))
            .OrderByDescending(c => c.Active).ThenByDescending(c => pair && c.Label != "").ToArray();
    }

    private void Populate(ListBox list, Choice[] choices)
    {
        list.ItemsSource = choices;
        var selected = choices.FirstOrDefault(c => c.Hero != null ? c.Hero.Id == enemy : c.Item!.Id == item)
                       ?? choices.FirstOrDefault();
        if (selected == null) return;
        list.SelectedItem = selected;
        Remember(selected);
        list.ScrollIntoView(selected);
    }

    private void UpdateLists(bool both)
    {
        if (updating) return;
        updating = true;
        resetting = false;
        LeftSearch.Tag = ByEnemy ? "搜索敌方英雄 / 英文名" : "搜索装备 / 英文名";
        RightSearch.Tag = ByEnemy ? "搜索装备名、英文名或类别" : "搜索敌方英雄或英文名";
        if (both) Populate(Primary, Options(ByEnemy, false, LeftSearch.Text));
        var primary = Primary.SelectedItem as Choice;
        MatchTitle.Text = primary == null ? "未选择" : primary.Name + (ByEnemy ? "  ·  反制装备" : "  ·  针对英雄");
        Populate(Matches, primary == null ? [] : Options(!ByEnemy, true, RightSearch.Text));
        NoPrimary.Visibility = primary == null ? Visibility.Visible : Visibility.Collapsed;
        NoMatch.Visibility = Matches.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
        updating = false;
        FillEditor();
    }

    private void FillEditor()
    {
        updating = true;
        resetting = false;
        bool show = Matches.SelectedItem != null;
        Editor.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        EmptyEditor.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        Editor.IsEnabled = !ReadOnly;
        if (show)
        {
            var equipment = CounterCatalog.Items.First(i => i.Id == item);
            var hero = CounterCatalog.Heroes.First(h => h.Id == enemy);
            ItemPicture.Source = CounterCard.ItemIcon(equipment.Name);
            ItemTitle.Text = equipment.Name;
            ItemTitle.ToolTip = equipment.English;
            TargetTitle.Text = $"针对 {hero.Name}  ·  {Category(equipment)} {equipment.Tier} 级";
            var rule = Rule;
            for (int i = 0; i < ranks.Length; i++) ranks[i].IsChecked = rule?.Priority == (RulePriority)i;
            RankInfo.Text = rule?.Priority switch
            {
                RulePriority.Required => "优先展示，开局最多显示三件。",
                RulePriority.Recommended => "同档优先覆盖更多敌方英雄。",
                RulePriority.Backup => "必选和推荐不足三件时补充。",
                RulePriority.Disabled => "这件装备不会因该英雄被推荐。",
                _ => "选择优先级即可添加这条规则。"
            };
            Reason.IsEnabled = Enabled(rule);
            Reason.Text = rule?.Reason ?? "";
            Count.Text = $"{Reason.Text.Length} / 14";
        }
        updating = false;
        Status();
    }

    private void Status()
    {
        var rule = Matches.SelectedItem == null ? null : Rule;
        Origin.Text = rule == null ? "" : rule.SelfId == Self ? (Self == 0 ? "全局规则" : "个人覆盖") :
            Self != 0 ? "继承全局" : "内置规则";
        ResetOne.Content = Self != 0 ? "此条恢复跟随全局" : "此条恢复默认";
        ResetOne.IsEnabled = rule?.SelfId == Self;
        var scope = ((ScopeEntry)Scope.SelectedItem).Name;
        int count = draft.Overrides.Count(r => r.SelfId == Self);
        ScopeInfo.Text = Self == 0
            ? $"全局已修改 {count} 条。选择你操控的英雄，即可为该英雄单独设置。"
            : $"仅在你操控{scope}时生效。已覆盖 {count} 条，其他规则跟随全局。";
        ResetScope.Content = resetting ? "再次点击确认恢复" :
            Self == 0 ? "恢复全局默认" : $"清除{scope}的全部覆盖";
        ResetScope.IsEnabled = count > 0 && !ReadOnly;
        SaveState.Text = ReadOnly ? "只读" : dirty ? "未保存" : "已保存";
        SaveState.Foreground = ColorOf(dirty ? "Gold" : "Sub");
        Discard.IsEnabled = Save.IsEnabled = dirty && !ReadOnly;
    }

    private void Change(RulePriority priority, string reason, bool refresh = true)
    {
        if (ReadOnly) return;
        try
        {
            draft.Set(new(Self, enemy, item, priority, reason));
            MarkChanged(refresh);
        }
        catch (InvalidDataException ex) { ShowError(ex.Message); }
    }

    private void MarkChanged(bool refresh = true)
    {
        resetting = false;
        ErrorBanner.Visibility = Visibility.Collapsed;
        dirty = true;
        if (refresh) UpdateLists(true); else Status();
    }

    private void TogglePair(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: Choice entry } || updating) return;
        if (ReadOnly) { UpdateLists(true); return; }
        Remember(entry);
        var previous = Rule;
        if (entry.Active && previous?.SelfId == Self && draft.Resolve(Self == 0 ? -1 : 0, enemy, item) == null)
        {
            draft.Reset(Self, enemy, item);
            MarkChanged();
        }
        else Change(entry.Active ? RulePriority.Disabled : RulePriority.Recommended, previous?.Reason ?? "");
    }

    private void PriorityClick(object sender, RoutedEventArgs e)
    {
        int index = Array.IndexOf(ranks, (RadioButton)sender);
        if (index >= 0 && !updating) Change((RulePriority)index, Rule?.Reason ?? "");
    }

    private void ResetOneClick(object sender, RoutedEventArgs e)
    {
        draft.Reset(Self, enemy, item);
        MarkChanged();
    }

    private void ResetScopeClick(object sender, RoutedEventArgs e)
    {
        if (!resetting) { resetting = true; Status(); return; }
        draft.ResetScope(Self);
        MarkChanged();
    }

    private void FilterClick(object sender, RoutedEventArgs e) => UpdateLists(false);
    private void SaveClick(object sender, RoutedEventArgs e) => TrySave();
    private void DiscardClick(object sender, RoutedEventArgs e)
    {
        draft = Saved.Clone();
        dirty = false;
        ErrorBanner.Visibility = Visibility.Collapsed;
        UpdateLists(true);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    public bool TrySave()
    {
        if (!dirty) return true;
        try
        {
            draft.Save(path);
            Saved = draft.Clone();
            dirty = false;
            ErrorBanner.Visibility = Visibility.Collapsed;
            UpdateLists(true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ShowError($"保存失败。{ex.Message} 请重试或撤销未保存的更改。");
            return false;
        }
    }
}
