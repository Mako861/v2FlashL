using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using DialogHostAvalonia;
using v2rayN.Desktop.Common;
using Avalonia.Layout;
using ServiceLib;
using ServiceLib.Manager;
using ServiceLib.V2Flux;
using V2Flux.Core;
using V2Flux.Integration;

namespace v2rayN.Desktop.Views;

public partial class V2FluxUserRulesWindow : Window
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
    public V2FluxUserRulesWindow() : this(globalRules: false)
    {
    }

    public V2FluxUserRulesWindow(bool globalRules = false)
    {
        _globalRules = globalRules;
        InitializeComponent();
        if (_globalRules)
        {
            Title = "Правила перед Global";
            tabRules.Header = Title;
        }
        gridRules.ItemsSource = _rows;
        RulesRawEditorTheme.Style(txtRawEditor);
        RulesRawEditorTheme.AttachColorizer(txtRawEditor, ActualThemeVariant);
        ActualThemeVariantChanged += (_, _) =>
        {
            RulesRawEditorTheme.AttachColorizer(txtRawEditor, ActualThemeVariant);
            RefreshRawStatus();
        };
        txtRawEditor.TextArea.Caret.PositionChanged += (_, _) => RefreshRawCaret();

        var settings = ConfigTextHandler.Config.V2FluxItem;
        LoadFromText((_globalRules ? settings?.GlobalRulesText : settings?.UserRulesText) ?? string.Empty);
        SetRawText(SerializeDocument());

        btnAdd.Click += (_, _) => AddNewRule();
        btnDuplicate.Click += (_, _) => DuplicateSelected();
        btnRaw.Click += (_, _) =>
        {
            tabs.SelectedIndex = 1;
            txtRawEditor.Focus();
        };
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
            RefreshRawStatus();
        };
        btnLoadedMihomo.Click += async (_, _) => await V2FluxConfigDialogs.ShowLoadedMihomoAsync(this);
        btnLoadedXray.Click += async (_, _) => await V2FluxConfigDialogs.ShowLoadedXrayAsync(this);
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
        RefreshRawStatus();
        RefreshRawCaret();
        UpdateLoadedButtons();
        Activated += (_, _) => UpdateLoadedButtons();
    }

    private void UpdateLoadedButtons()
    {
        var host = V2FluxHost.Current;
        var mihomoAvailable = host.GetLoadedMihomoConfig() is not null;
        var xrayAvailable = host.GetLoadedXrayConfig() is not null;
        btnLoadedMihomo.IsEnabled = mihomoAvailable;
        btnLoadedXray.IsEnabled = xrayAvailable;
        if (!mihomoAvailable)
            ToolTip.SetTip(btnLoadedMihomo, "Доступно при запущенном managed-профиле (TUN/VPN).");
        if (!xrayAvailable)
            ToolTip.SetTip(btnLoadedXray, "Доступно при запущенном managed-профиле (TUN/VPN).");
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
        RefreshRawStatus();
    }

    private void RefreshRawStatus()
    {
        if (txtRawStatus is null || txtRawErrorCount is null || txtRawFirstError is null || emptyState is null || txtRawEditor is null)
        {
            return;
        }
        var text = GetRawText();
        var entries = UserRulesDocument.Parse(text, MihomoConfigGenerator.ProxyName);
        var rules = entries.Where(x => x.Kind is UserRuleEntryKind.Rule or UserRuleEntryKind.DisabledRule).ToList();
        var enabledErrors = entries.Where(x => x.Kind == UserRuleEntryKind.Rule && x.Error is not null).ToList();
        var invalid = entries.Where(x => x.Kind == UserRuleEntryKind.Invalid).ToList();
        var errors = enabledErrors.Count + invalid.Count;
        txtRawStatus.Text = $"Активно {rules.Count(x => x.Enabled)} · off {rules.Count(x => !x.Enabled)}";
        txtRawErrorCount.Text = $"Ошибок: {errors}";
        var danger = ThemeBrush("SemiColorDanger");
        var muted = ThemeBrush("SemiColorText3");
        txtRawErrorCount.Foreground = errors > 0 ? danger : muted;
        // Report the earliest error by line number, not semantic errors before
        // lexical ones regardless of position.
        var first = enabledErrors.Concat(invalid).OrderBy(x => x.LineNumber).FirstOrDefault();
        txtRawFirstError.Text = first is not null
            ? $"Строка {first.LineNumber}: {first.Error}"
            : "Ошибок нет · формат: TYPE,VALUE,POLICY[,no-resolve] · комментарии # или //";
        txtRawFirstError.Foreground = first is not null ? danger : muted;
        emptyState.IsVisible = string.IsNullOrWhiteSpace(text);
    }

    private void RefreshRawCaret()
    {
        if (txtRawCaret is null || txtRawEditor?.TextArea is null)
        {
            return;
        }
        var caret = txtRawEditor.TextArea.Caret;
        txtRawCaret.Text = $"Строка {caret.Line}, столбец {caret.Column}";
    }

    private IBrush? ThemeBrush(string key)
        => Application.Current?.TryFindResource(key, ActualThemeVariant, out var value) == true ? value as IBrush : null;

    private string GetRawText() => txtRawEditor?.Text ?? string.Empty;

    private void SetRawText(string text)
    {
        if (txtRawEditor is not null && txtRawEditor.Text != text)
        {
            txtRawEditor.Text = text;
        }
        RefreshRawStatus();
    }

    private string CurrentDocumentText()
        => tabs.SelectedIndex == 1 ? GetRawText() : SerializeDocument();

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
                Title = "Экспорт правил v2Flux",
                SuggestedFileName = "v2flux-rules.txt",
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
            await writer.WriteAsync(CurrentDocumentText());
            NoticeManager.Instance.SendMessageEx("Правила v2Flux экспортированы.");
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
                Title = "Импорт правил v2Flux",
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
            if (!string.IsNullOrWhiteSpace(CurrentDocumentText()))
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
            NoticeManager.Instance.SendMessageEx("Правила v2Flux импортированы. Нажмите «Сохранить», чтобы применить.");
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
            var host = V2FluxHost.Current;
            var yaml = _globalRules
                ? (host as V2FluxHostImpl)?.BuildPreviewMihomoConfig(userRulesText: null, globalRulesText: text)
                : host.BuildPreviewMihomoConfig(text);
            var beforeStart = false;
            if (yaml is null)
            {
                // No running plan yet: build the preview for the active managed
                // profile from its source, without creating a plan or binding ports.
                var activeProfile = await ConfigTextHandler.GetDefaultServer();
                if (activeProfile is null)
                {
                    NoticeManager.Instance.SendMessageEx("Нет активного профиля. Активируйте v2Flux-профиль и повторите.");
                    return;
                }
                if (!host.IsV2Flux(activeProfile))
                {
                    NoticeManager.Instance.SendMessageEx("Активный профиль не является v2Flux managed-профилем. Предпросмотр Mihomo доступен только для v2Flux-профилей.");
                    return;
                }
                yaml = host.BuildPreviewMihomoConfig(
                    activeProfile,
                    userRulesText: _globalRules ? null : text,
                    globalRulesText: _globalRules ? text : null);
                if (yaml is null)
                {
                    NoticeManager.Instance.SendMessageEx("Не удалось построить предпросмотр: источник активного v2Flux-профиля не найден или не читается.");
                    return;
                }
                beforeStart = true;
            }
            var previewTitle = _globalRules
                ? "Предпросмотр: правила перед Global"
                : "Предпросмотр Mihomo-конфига";
            var subtitle = beforeStart
                ? "Предпросмотр до запуска активного v2Flux-профиля: порты и креды (bridge/protect/controller) — заглушки и будут назначены при старте; секреты скрыты. Изменения ещё не применены — нажмите «Сохранить»."
                : "Текущий работающий план + правила редактора. Это предпросмотр: изменения ещё не применены — нажмите «Сохранить».";
            var previewNotes = new List<string>
            {
                "Правила из Xray routing уже перенесены в Mihomo; счётчики и причины пропусков — в начале YAML.",
                "Секреты (пароли, ключи, controller secret) в показе скрыты.",
            };
            if (beforeStart)
            {
                previewNotes.Add("Профиль ещё не запущен: YAML собран из источника активного managed-профиля; план, архив и рабочие файлы не изменялись.");
            }
            await V2FluxConfigDialogs.ShowPreviewAsync(
                this,
                previewTitle,
                yaml,
                subtitle,
                previewNotes,
                V2FluxCodeKind.Yaml);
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
            config.V2FluxItem ??= new();
            if (_globalRules)
            {
                config.V2FluxItem.GlobalRulesText = text;
            }
            else
            {
                config.V2FluxItem.UserRulesText = text;
            }
            if (await ConfigTextHandler.SaveConfig() != 0)
            {
                txtError.Text = "Не удалось сохранить правила. Попробуйте ещё раз.";
                return;
            }
            var count = entries.Count(x => x.Kind == UserRuleEntryKind.Rule);
            LoadFromText(text);
            SetRawText(SerializeDocument());
            // Apply to a running managed Mihomo without dropping TUN/cores; a
            // full reload is only needed when no managed plan is running or TUN
            // settings changed.
            var hotReload = await V2FluxHost.Current.TryHotReloadConfigAsync();
            if (hotReload.Success)
            {
                NoticeManager.Instance.SendMessageEx($"Правила сохранены и применены без перезапуска ядер ({count}).");
            }
            else
            {
                NoticeManager.Instance.SendMessageEx($"Правила сохранены ({count}). Ядра перезапускаются…");
                // Apply immediately: the main window reloads the active profile.
                ServiceLib.ViewModels.StatusBarViewModel.Instance.ReloadRequested.Publish();
            }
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
            // Preserve unknown flags so Revalidate reports them instead of
            // silently dropping part of the rule.
            var flags = value
                .Split([','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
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
