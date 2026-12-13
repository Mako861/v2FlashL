using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DialogHostAvalonia;
using v2rayN.Desktop.Common;
using Avalonia.Layout;
using ServiceLib;
using ServiceLib.Manager;
using ServiceLib.V2FlashL;
using V2FlashL.Core;
using V2FlashL.Integration;

namespace v2rayN.Desktop.Views;

public partial class V2FlashLUserRulesWindow : Window
{
    private readonly List<UserRuleEntry> _entries = [];
    private readonly ObservableCollection<RuleRow> _rows = [];
    private readonly bool _globalRules;
    private bool _saving;
    private bool _syncing;
    private int _lastTabIndex;
    private string _search = string.Empty;

    public IReadOnlyList<string> RuleTypes { get; } = UserRuleTextParser.SupportedTypes
        .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
        .ToList();

    public IReadOnlyList<string> Policies { get; } = ["DIRECT", "PROXY", "REJECT"];

    // Avalonia's compiled XAML requires a public parameterless constructor.
    public V2FlashLUserRulesWindow() : this(globalRules: false)
    {
    }

    public V2FlashLUserRulesWindow(bool globalRules = false)
    {
        _globalRules = globalRules;
        InitializeComponent();
        if (_globalRules)
        {
            Title = "Правила перед Global";
            tabRules.Header = Title;
        }
        gridRules.ItemsSource = _rows;
        var settings = ConfigTextHandler.Config.V2FlashLItem;
        LoadFromText((_globalRules ? settings?.GlobalRulesText : settings?.UserRulesText) ?? string.Empty);
        SetRawText(SerializeDocument());

        btnAdd.Click += (_, _) => AddNewRule();
        btnDuplicate.Click += (_, _) => DuplicateSelected();
        btnRaw.Click += (_, _) => tabs.SelectedIndex = 1;
        btnApplyRaw.Click += (_, _) =>
        {
            LoadFromText(GetRawText());
            tabs.SelectedIndex = 0;
            SetRawText(SerializeDocument());
        };
        btnFormatRaw.Click += (_, _) =>
        {
            LoadFromText(GetRawText());
            SetRawText(SerializeDocument());
        };
        btnPreview.Click += BtnPreview_Click;
        btnExportRules.Click += async (_, _) => await ExportRulesAsync();
        btnImportRules.Click += async (_, _) => await ImportRulesAsync();
        btnCancel.Click += (_, _) => Close();
        btnSave.Click += BtnSave_Click;
        tabs.SelectionChanged += Tabs_SelectionChanged;
        txtSearch.TextChanged += (_, _) =>
        {
            _search = txtSearch.Text?.Trim() ?? string.Empty;
            RebuildRows();
        };
        _lastTabIndex = tabs.SelectedIndex;
        UpdateStatus();
    }

    private void Tabs_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || tabs.SelectedIndex < 0)
        {
            return;
        }

        var previous = _lastTabIndex;
        _lastTabIndex = tabs.SelectedIndex;
        if (previous == tabs.SelectedIndex)
        {
            return;
        }

        _syncing = true;
        try
        {
            if (previous == 1 && tabs.SelectedIndex == 0)
            {
                LoadFromText(GetRawText());
            }
            else if (previous == 0 && tabs.SelectedIndex == 1)
            {
                SetRawText(SerializeDocument());
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    private void RawText_Changed(object? sender, EventArgs e)
    {
        if (txtRawStatus is null)
        {
            return;
        }
        var entries = UserRulesDocument.Parse(GetRawText(), MihomoConfigGenerator.ProxyName);
        var rules = entries.Where(x => x.Kind is UserRuleEntryKind.Rule or UserRuleEntryKind.DisabledRule).ToList();
        var errors = rules.Count(x => x.Error is not null) + entries.Count(x => x.Kind == UserRuleEntryKind.Invalid);
        txtRawStatus.Text = $"Правил: {rules.Count(x => x.Enabled)}, выключено: {rules.Count(x => !x.Enabled)}, ошибок: {errors}";
    }

    private string GetRawText() => txtRawEditor?.Text ?? string.Empty;

    private void SetRawText(string text)
    {
        if (txtRawEditor is not null && txtRawEditor.Text != text)
        {
            txtRawEditor.Text = text;
        }
    }

    private void LoadFromText(string text)
    {
        _entries.Clear();
        _entries.AddRange(UserRulesDocument.Parse(text, MihomoConfigGenerator.ProxyName));
        RebuildRows();
    }

    private string SerializeDocument() => UserRulesDocument.Serialize(_entries);

    private void RebuildRows()
    {
        _rows.Clear();
        foreach (var row in _entries
                     .Where(entry => entry.Kind is UserRuleEntryKind.Rule or UserRuleEntryKind.DisabledRule)
                     .Select(entry => new RuleRow(entry))
                     .Where(row => MatchesSearch(row)))
        {
            _rows.Add(row);
        }
        UpdateStatus();
    }

    private bool MatchesSearch(RuleRow row)
    {
        if (_search.Length == 0)
        {
            return true;
        }
        return row.Type.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Value.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Policy.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Flags.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Error.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private void AddNewRule()
    {
        var entry = new UserRuleEntry
        {
            Kind = UserRuleEntryKind.Rule,
            Rule = new UserRule("DOMAIN-SUFFIX", string.Empty, "DIRECT"),
        };
        entry.Error = UserRulesDocument.Validate(entry.Rule);
        _entries.Add(entry);
        _search = string.Empty;
        if (txtSearch is not null) txtSearch.Text = string.Empty;
        RebuildRows();
        if (_rows.Count > 0)
        {
            gridRules.SelectedItem = _rows[^1];
            gridRules.ScrollIntoView(_rows[^1], null);
        }
    }

    private void DuplicateSelected()
    {
        if (gridRules.SelectedItem is not RuleRow selected || selected.Entry.Rule is not { } rule)
        {
            return;
        }
        var entry = new UserRuleEntry
        {
            Kind = selected.Entry.Kind,
            Rule = rule with { },
        };
        entry.Error = UserRulesDocument.Validate(entry.Rule);
        var index = _entries.IndexOf(selected.Entry);
        _entries.Insert(Math.Max(index + 1, 0), entry);
        RebuildRows();
    }

    private void DeleteRow_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.DataContext is RuleRow row)
        {
            _entries.Remove(row.Entry);
            _rows.Remove(row);
            UpdateStatus();
        }
    }

    private void MoveUpRow_Click(object? sender, RoutedEventArgs e) => MoveRow(sender, -1);

    private void MoveDownRow_Click(object? sender, RoutedEventArgs e) => MoveRow(sender, 1);

    private void MoveRow(object? sender, int delta)
    {
        if ((sender as Button)?.DataContext is not RuleRow row || _search.Length > 0)
        {
            return;
        }
        var visible = _rows.ToList();
        var index = visible.IndexOf(row);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= visible.Count)
        {
            return;
        }

        var entryIndex = _entries.IndexOf(row.Entry);
        var otherIndex = _entries.IndexOf(visible[target].Entry);
        if (entryIndex < 0 || otherIndex < 0)
        {
            return;
        }
        (_entries[entryIndex], _entries[otherIndex]) = (_entries[otherIndex], _entries[entryIndex]);
        RebuildRows();
        gridRules.SelectedItem = _rows.FirstOrDefault(x => ReferenceEquals(x.Entry, row.Entry));
    }

    private void UpdateStatus()
    {
        var rules = _entries.Where(x => x.Kind is UserRuleEntryKind.Rule or UserRuleEntryKind.DisabledRule).ToList();
        var errors = rules.Count(x => x.Kind == UserRuleEntryKind.Rule && x.Error is not null)
            + _entries.Count(x => x.Kind == UserRuleEntryKind.Invalid);
        if (txtCount is not null)
        {
            txtCount.Text = $"Активных: {rules.Count(x => x.Enabled)} / всего: {rules.Count}";
        }
        if (txtErrors is not null)
        {
            txtErrors.Text = errors == 0 ? "Ошибок нет" : $"Ошибок: {errors}";
        }
        if (txtError is not null && errors == 0)
        {
            txtError.Text = string.Empty;
        }
    }

    private void RefreshRowErrors()
    {
        foreach (var row in _rows)
        {
            row.Revalidate();
        }
        UpdateStatus();
    }

    private async Task ExportRulesAsync()
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
            {
                return;
            }
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Экспорт правил v2FlashL",
                SuggestedFileName = "v2flashl-rules.txt",
                FileTypeChoices =
                [
                    new FilePickerFileType("Текстовый файл") { Patterns = ["*.txt"] }
                ],
            });
            if (file is null)
            {
                return;
            }
            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            await writer.WriteAsync(SerializeDocument());
            NoticeManager.Instance.SendMessageEx("Правила v2FlashL экспортированы.");
        }
        catch (Exception ex)
        {
            txtError.Text = $"Не удалось экспортировать правила: {ex.GetType().Name}";
        }
    }

    private async Task ImportRulesAsync()
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
            {
                return;
            }
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Импорт правил v2FlashL",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Текстовый файл") { Patterns = ["*.txt"] }
                ],
            });
            if (files.Count == 0)
            {
                return;
            }
            var content = string.Empty;
            await using (var stream = await files[0].OpenReadAsync())
            using (var reader = new StreamReader(stream))
            {
                content = await reader.ReadToEndAsync();
            }
            if (_entries.Any(x => x.Kind is UserRuleEntryKind.Rule or UserRuleEntryKind.DisabledRule))
            {
                var confirmed = await UI.ShowYesNo("Заменить текущий набор правил содержимым файла?");
                if (confirmed != ButtonResult.Yes)
                {
                    return;
                }
            }
            LoadFromText(content);
            SetRawText(SerializeDocument());
            txtError.Text = "Правила импортированы. Проверьте таблицу и нажмите «Сохранить».";
            NoticeManager.Instance.SendMessageEx("Правила v2FlashL импортированы. Нажмите «Сохранить», чтобы применить.");
        }
        catch (Exception ex)
        {
            txtError.Text = $"Не удалось импортировать правила: {ex.GetType().Name}";
        }
    }

    private async void BtnPreview_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            RefreshRowErrors();
            var text = tabs.SelectedIndex == 0 ? SerializeDocument() : GetRawText();
            var host = V2FlashLHost.Current;
            var yaml = _globalRules
                ? (host as V2FlashLHostImpl)?.BuildPreviewMihomoConfig(userRulesText: null, globalRulesText: text)
                : host.BuildPreviewMihomoConfig(text);
            if (yaml is null)
            {
                NoticeManager.Instance.SendMessageEx("Активный v2FlashL-профиль ещё не запущен. Активируйте профиль, нажмите Reload и повторите.");
                return;
            }
            var previewTitle = _globalRules ? "Текущий работающий план + правила перед Global" : "Текущий работающий план + правила редактора";
            var preview = new V2FlashLConfigPreviewWindow(previewTitle, yaml);
            await preview.ShowDialog(this);
        }
        catch (Exception ex)
        {
            NoticeManager.Instance.SendMessageEx($"Не удалось открыть предпросмотр: {ex.GetType().Name}.");
        }
    }

    private async void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        if (_saving)
        {
            return;
        }
        _saving = true;
        btnSave.IsEnabled = false;
        txtError.Text = string.Empty;
        try
        {
            var text = tabs.SelectedIndex == 0 ? SerializeDocument() : GetRawText();
            var entries = UserRulesDocument.Parse(text, MihomoConfigGenerator.ProxyName);
            var enabledErrors = entries
                .Where(x => x.Kind == UserRuleEntryKind.Rule && x.Error is not null)
                .ToList();
            var invalid = entries.Where(x => x.Kind == UserRuleEntryKind.Invalid).ToList();
            if (enabledErrors.Count > 0 || invalid.Count > 0)
            {
                var first = enabledErrors.FirstOrDefault()?.Error ?? invalid.FirstOrDefault()?.Error;
                txtError.Text = $"Исправьте ошибки перед сохранением: {enabledErrors.Count + invalid.Count}. {first}";
                return;
            }

            var config = ConfigTextHandler.Config;
            config.V2FlashLItem ??= new();
            if (_globalRules)
            {
                config.V2FlashLItem.GlobalRulesText = text;
            }
            else
            {
                config.V2FlashLItem.UserRulesText = text;
            }
            if (await ConfigTextHandler.SaveConfig() != 0)
            {
                txtError.Text = "Не удалось сохранить правила. Попробуйте ещё раз.";
                return;
            }
            var count = entries.Count(x => x.Kind == UserRuleEntryKind.Rule);
            LoadFromText(text);
            SetRawText(SerializeDocument());
            NoticeManager.Instance.SendMessageEx($"Правила сохранены, собраны ({count}). Ядра перезапускаются.");
            // Apply immediately: the main window reloads the active profile.
            ServiceLib.ViewModels.StatusBarViewModel.Instance.ReloadRequested.Publish();
            Close();
        }
        catch (Exception ex)
        {
            txtError.Text = $"Ошибка сохранения: {ex.GetType().Name}";
        }
        finally
        {
            _saving = false;
            btnSave.IsEnabled = true;
        }
    }
}

/// <summary>Editable view of a single rules-document entry.</summary>
public sealed class RuleRow : INotifyPropertyChanged
{
    public UserRuleEntry Entry { get; }

    public RuleRow(UserRuleEntry entry)
    {
        Entry = entry;
    }

    public bool Enabled
    {
        get => Entry.Kind == UserRuleEntryKind.Rule;
        set
        {
            if (value == Enabled) return;
            Entry.Kind = value ? UserRuleEntryKind.Rule : UserRuleEntryKind.DisabledRule;
            Revalidate();
            OnPropertyChanged();
        }
    }

    public string Type
    {
        get => Entry.Rule?.Type ?? string.Empty;
        set
        {
            if (Entry.Rule is null || Entry.Rule.Type == value) return;
            Entry.Rule = Entry.Rule with { Type = value };
            Revalidate();
            OnPropertyChanged();
        }
    }

    public string Value
    {
        get => Entry.Rule?.Value ?? string.Empty;
        set
        {
            if (Entry.Rule is null || Entry.Rule.Value == value) return;
            Entry.Rule = Entry.Rule with { Value = value };
            Revalidate();
            OnPropertyChanged();
        }
    }

    public string Policy
    {
        get
        {
            if (Entry.Rule is null) return "DIRECT";
            return UserRulesDocument.TryNormalizePolicy(Entry.Rule.Policy, out var normalized) ? normalized : Entry.Rule.Policy;
        }
        set
        {
            if (Entry.Rule is null || Entry.Rule.Policy == value) return;
            Entry.Rule = Entry.Rule with { Policy = value };
            Revalidate();
            OnPropertyChanged();
        }
    }

    public string Flags
    {
        get => Entry.Rule?.Flags is { Count: > 0 } flags ? string.Join(',', flags) : string.Empty;
        set
        {
            if (Entry.Rule is null) return;
            var flags = value
                .Split([','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(x => string.Equals(x, "no-resolve", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.ToLowerInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            Entry.Rule = Entry.Rule with { Flags = flags };
            Revalidate();
            OnPropertyChanged();
        }
    }

    public string Error => Entry.Error ?? string.Empty;

    public void Revalidate()
    {
        Entry.Error = Entry.Rule is null ? "нет правила" : UserRulesDocument.Validate(Entry.Rule);
        OnPropertyChanged(nameof(Error));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
