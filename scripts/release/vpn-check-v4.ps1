<#
.SYNOPSIS
    Диагностика VPN-клиентов на Windows. Только читает систему, ничего в ней не меняет.

.DESCRIPTION
    Собирает отчёт о сети, прокси, VPN-клиентах и защите и сохраняет его в HTML-файл
    на рабочем столе. Файл никуда не отправляется: пользователь сам решает, кому его переслать.
    Страница самодостаточная: стили и скрипт внутри, внешних ссылок нет, открывается офлайн.

    Что попадает в отчёт:
      - версия Windows, время и часовой пояс, свободное место на диске C;
      - запущенные и установленные VPN-клиенты, их службы, драйверы, логи и падения;
      - настройки прокси: системный, WinHTTP, переменные окружения, политики браузеров;
      - сетевые адаптеры, маршруты, DNS, hosts, фаервол, антивирусы;
      - доступность сайтов напрямую и через локальные порты VPN-клиентов.

    Что скрипт делает, чтобы не собрать лишнего:
      - всегда скрывает ссылки подписок, ключи, пароли, токены и пути в URL,
        имя пользователя и компьютера, MAC-адреса, BSSID и DUID;
      - без -Full не собирает SSID Wi-Fi, город по IP, полные списки программ, расширений,
        задач, автозагрузки, угроз и исключений Defender, адреса корпоративных VPN и NRPT,
        а в логах клиентов прячет домены, внешние IP и UUID.

    Куда скрипт обращается по сети (владельцы этих сервисов видят IP пользователя):
      ya.ru, google.com, youtube.com, github.com, raw.githubusercontent.com: проверка доступа;
      ipinfo.io: внешний IP и страна;
      DNS 1.1.1.1, 8.8.8.8, 77.88.8.8 и ping до них: проверка DNS и связи;
      сервер из -Server, если он задан.

    Чужие программы скрипт не запускает: версии берёт из свойств файлов.
    Права администратора не нужны. С ними в отчёте будет больше данных о Defender и фаерволе.

.PARAMETER Server
    Адрес VPN-сервера для проверки TCP и TLS, например nl1.example.com:443. Без порта берётся 443.

.PARAMETER Full
    Расширенный отчёт: полные списки и данные, перечисленные выше. Включать, только если
    без этого не обойтись, и предупредить пользователя.

.PARAMETER OutFile
    Куда сохранить отчёт. По умолчанию: рабочий стол, vpn-diag_<дата>_<время>.html.

.PARAMETER NoOpen
    Не открывать проводник с отчётом после завершения.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\vpn-check-v4.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\vpn-check-v4.ps1 -Server nl1.example.com:443 -Full
#>
[CmdletBinding()]
param(
    [string] $Server = '',
    [switch] $Full,
    [string] $OutFile = '',
    [switch] $NoOpen
)

$ScriptVersion = 'v4 (2026-10-05)'
$ProgressPreference = 'SilentlyContinue'


#region ============ Настройки и каталог клиентов ============

# Семейства клиентов: по началу имени процесса (регулярка) определяем, какой клиент запущен
$ClientFamilies = @(
    @{ Name = 'v2rayN';            Process = 'v2rayN' }
    @{ Name = 'Clash Verge';       Process = 'clash-verge|verge-mihomo' }
    @{ Name = 'Happ';              Process = 'happ' }
    @{ Name = 'Hiddify';           Process = 'hiddify' }
    @{ Name = 'NekoRay/Throne';    Process = 'nekoray|nekobox|throne' }
    @{ Name = 'Karing';            Process = 'karing' }
    @{ Name = 'FlClash';           Process = 'flclash' }
    @{ Name = 'AmneziaVPN';        Process = 'amneziavpn$' }
    @{ Name = 'Outline';           Process = 'outline' }
    @{ Name = 'WireGuard';         Process = 'wireguard' }
    @{ Name = 'Psiphon';           Process = 'psiphon' }
    @{ Name = 'zapret/GoodbyeDPI'; Process = 'winws|goodbyedpi' }
)

# Ядра, которые клиенты запускают отдельным процессом. Ядро без клиента: остаток от упавшего клиента
$CoreProcessNames = 'xray', 'sing-box', 'mihomo'

# Слова, по которым узнаём файлы, процессы, порты, правила фаервола и события VPN-клиентов
$ClientPattern = 'v2rayN|xray|sing-box|mihomo|clash|verge|happ|hiddify|nekoray|nekobox|throne|karing|flclash|amnezia|outline|wireguard|psiphon|winws|goodbyedpi'

# Шире: ещё драйверы и общие слова. Для служб, драйверов, автозагрузки и задач планировщика
$NetworkPattern = "$ClientPattern|zapret|windivert|wintun|openvpn|\bvpn\b|\bproxy\b"

# Папки клиентов в AppData и LocalAppData, где ищем логи
$ClientDataDirPattern = 'clash|v2ray|happ|hiddify|mihomo|nekoray|throne|karing|flclash'

# Программы, которые часто мешают VPN: антивирусы, фильтры трафика, чужие VPN, виртуализация.
# Без -Full из списка установленных программ в отчёт попадают только они
$InterferingSoftwarePattern = "$NetworkPattern|kaspersky|касперск|\beset\b|avast|\bavg\b|dr\.?web|norton|bitdefender|mcafee|\b360\b|comodo|adguard|netlimiter|glasswire|fiddler|proxifier|hamachi|zerotier|tailscale|warp|virtualbox|vmware|npcap|winpcap"

# Clash Verge Rev хранит настройки и логи здесь
$ClashVergeDataDir = "$env:APPDATA\io.github.clash-verge-rev.clash-verge-rev"

# Из verge.yaml берём только строки с этими префиксами
$ClashVergeSettingsPattern = '^(enable_|verge_\w*port|clash_core|proxy_auto|system_proxy|tun_|enable_dns)'

# Из базового config.yaml берём только эти разделы верхнего уровня.
# Серверы, группы, правила и провайдеры (там адреса и ключи) пропускаются целиком
$ClashConfigAllowedKeys = @(
    'mixed-port', 'port', 'socks-port', 'redir-port', 'tproxy-port', 'allow-lan', 'bind-address',
    'mode', 'log-level', 'ipv6', 'unified-delay', 'tcp-concurrent', 'find-process-mode',
    'external-controller', 'global-client-fingerprint', 'geodata-mode', 'tun', 'dns', 'sniffer', 'profile'
)

# Где браузеры хранят профили. Engine определяет, как читать расширения:
#   chromium: <профиль>\Extensions\<id>\<версия>\manifest.json
#   firefox:  <профиль>\extensions.json
$BrowserProfileRoots = [ordered]@{

    # --- Chromium ---
    'Chrome' = @{
        Engine = 'chromium'
        Path   = "$env:LOCALAPPDATA\Google\Chrome\User Data"
    }
    'Edge' = @{
        Engine = 'chromium'
        Path   = "$env:LOCALAPPDATA\Microsoft\Edge\User Data"
    }
    'Yandex' = @{
        Engine = 'chromium'
        Path   = "$env:LOCALAPPDATA\Yandex\YandexBrowser\User Data"
    }
    'Opera' = @{
        Engine = 'chromium'
        Path   = "$env:APPDATA\Opera Software\Opera Stable"
    }
    'Opera GX' = @{
        Engine = 'chromium'
        Path   = "$env:APPDATA\Opera Software\Opera GX Stable"
    }
    '360' = @{
        Engine = 'chromium'
        Path   = "$env:LOCALAPPDATA\360ChromeX\Chrome\User Data"
    }
    'Brave' = @{
        Engine = 'chromium'
        Path   = "$env:LOCALAPPDATA\BraveSoftware\Brave-Browser\User Data"
    }
    'Vivaldi' = @{
        Engine = 'chromium'
        Path   = "$env:LOCALAPPDATA\Vivaldi\User Data"
    }

    # --- Firefox ---
    'Firefox' = @{
        Engine = 'firefox'
        Path   = "$env:APPDATA\Mozilla\Firefox\Profiles"
    }
}

# Браузеры с особой отметкой: она видна в разделе «Установленные браузеры» и попадает в сводку как [!].
# Pattern проверяется по названию браузера и пути к нему
$BrowserWarnings = @(
    @{ Pattern = '(?i)yandex|яндекс'; Label = 'ПОВЫШЕННАЯ ОПАСНОСТЬ' }
)

# Где Windows регистрирует установленные браузеры
$BrowserRegistryRoots = @(
    'HKLM:\SOFTWARE\Clients\StartMenuInternet'
    'HKLM:\SOFTWARE\WOW6432Node\Clients\StartMenuInternet'
    'HKCU:\SOFTWARE\Clients\StartMenuInternet'
)

# Разделы политик, где задают прокси, DNS и принудительные расширения
$PolicyKeys = @(
    'HKLM:\SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings'
    'HKCU:\SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings'
    'HKLM:\SOFTWARE\Policies\Google\Chrome'
    'HKCU:\SOFTWARE\Policies\Google\Chrome'
    'HKLM:\SOFTWARE\Policies\Microsoft\Edge'
    'HKCU:\SOFTWARE\Policies\Microsoft\Edge'
    'HKLM:\SOFTWARE\Policies\YandexBrowser'
    'HKLM:\SOFTWARE\Policies\Mozilla\Firefox'
)
# Без -Full из политик показываем только значения, относящиеся к сети
$PolicyRelevantPattern = '(?i)proxy|pac|dns|doh|quic|extension|vpn|autoconfig'

$UninstallKeys = @(
    'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
    'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
)

# Адреса для проверок
$TestSites      = 'https://ya.ru', 'https://www.google.com', 'https://www.youtube.com', 'https://github.com', 'https://raw.githubusercontent.com'
$TestDnsServers = '1.1.1.1', '8.8.8.8', '77.88.8.8'
$IpInfoUrl      = 'https://ipinfo.io/json'

#endregion


#region ============ Помощники ============

# Группа, в которую попадают следующие разделы отчёта (глава в оглавлении)
$script:ReportGroup = ''
function Set-ReportGroup([string] $Name) { $script:ReportGroup = $Name }

# Один раздел отчёта. Вывод блока превращается в блоки отчёта (таблицы, пары, текст).
# Ошибка внутри раздела не ломает весь отчёт: в разделе появится блок с текстом ошибки
function Invoke-Section([string] $Title, [scriptblock] $Body) {
    Write-Host "  $Title"
    try { $output = @(& $Body 2>&1) }
    catch { $output = @(New-ReportBlock -Kind text -Lines "Ошибка: $_" -Tone error) }
    [pscustomobject]@{ Group = $script:ReportGroup; Title = $Title; Blocks = @(ConvertTo-ReportBlocks $output) }
}

# --- Блоки отчёта ---
# Раздел состоит из блоков. Виды блоков и откуда они берутся:
#   table:   таблица (Columns, Rows). Подряд идущие объекты с одинаковыми свойствами, например из Select-Object
#   kv:      пары «параметр: значение» с подзаголовками (Items). Show-Properties и Show-KeyValue
#   text:    строки-пояснения (Lines). Обычные строки в выводе раздела
#   raw:     моноширинный вывод утилиты, конфиг, список путей (Lines). Show-Raw
#   heading: подзаголовок внутри раздела (Text). Show-Heading
# Format-Table и Format-List в разделах не нужны: оформлением занимается HTML

function New-ReportBlock {
    param([string] $Kind, [string[]] $Lines, $Items, [string[]] $Columns, $Rows, [string] $Text, [string] $Tone)
    [pscustomobject]@{
        PSTypeName = 'Report.Block'
        Kind       = $Kind
        Lines      = $Lines
        Items      = $Items
        Columns    = $Columns
        Rows       = $Rows
        Text       = $Text
        Tone       = $Tone
    }
}

function Remove-EdgeBlankLines([string[]] $Lines) {
    $first = 0
    $last = $Lines.Count - 1
    while ($first -le $last -and -not $Lines[$first].Trim()) { $first++ }
    while ($last -ge $first -and -not $Lines[$last].Trim()) { $last-- }
    if ($first -le $last) { $Lines[$first..$last] }
}

# Значение ячейки или пары строкой: да/нет, дата без секунд, списки через запятую
function Format-Cell($Value) {
    if ($null -eq $Value) { return '' }
    if ($Value -is [string]) { return $Value }
    if ($Value -is [bool]) { if ($Value) { return 'да' } else { return 'нет' } }
    if ($Value -is [datetime]) { return $Value.ToString('yyyy-MM-dd HH:mm') }
    if ($Value -is [System.Collections.IEnumerable]) { return (@($Value | ForEach-Object { Format-Cell $_ }) -join ', ') }
    "$Value"
}

# Вывод утилиты, конфиг, список путей: показывается моноширинным шрифтом как есть
function Show-Raw {
    param([Parameter(ValueFromPipeline = $true)] $Line)
    begin { $lines = New-Object System.Collections.Generic.List[string] }
    process { if ($null -ne $Line) { foreach ($part in "$Line" -split "`r?`n") { $lines.Add($part) } } }
    end {
        $trimmed = @(Remove-EdgeBlankLines $lines.ToArray())
        if ($trimmed.Count) { New-ReportBlock -Kind raw -Lines $trimmed }
    }
}

# Свойства объекта парами «параметр: значение». Property: какие свойства и в каком порядке, по умолчанию все
function Show-Properties {
    [CmdletBinding(PositionalBinding = $false)]
    param([Parameter(ValueFromPipeline = $true)] $InputObject, [Parameter(Position = 0)] [string[]] $Property)
    process {
        if ($null -eq $InputObject) { return }
        $names = if ($Property) { $Property } else { @($InputObject.PSObject.Properties | ForEach-Object Name) }
        $items = foreach ($name in $names) { [pscustomobject]@{ Type = 'pair'; Key = $name; Value = Format-Cell $InputObject.$name } }
        New-ReportBlock -Kind kv -Items @($items)
    }
}

# Вывод утилиты вида «Параметр . . . : значение» (ipconfig, netsh, w32tm) превращается в пары.
# Строка без отступа и без значения становится подзаголовком (например, «Адаптер Ethernet:»),
# строка с большим отступом продолжает значение предыдущего параметра (второй DNS-сервер в ipconfig)
function Show-KeyValue {
    param([Parameter(ValueFromPipeline = $true)] $Line)
    begin { $items = New-Object System.Collections.Generic.List[object] }
    process {
        $text = "$Line".TrimEnd()
        if (-not $text.Trim()) { return }
        $previous = if ($items.Count) { $items[$items.Count - 1] } else { $null }
        if ($text -match '^\s{20,}(\S.*)$' -and $previous.Type -eq 'pair') {
            $previous.Value = (@($previous.Value, $Matches[1].Trim()) | Where-Object { $_ }) -join ', '
        }
        elseif ($text -match '^(?<indent>\s*)(?<key>[^:]+?)(?:\s*\.)*\s*:\s*(?<value>.*)$') {
            $type = if (-not $Matches.indent -and -not $Matches.value) { 'heading' } else { 'pair' }
            $items.Add([pscustomobject]@{ Type = $type; Key = $Matches.key.Trim(); Value = $Matches.value.Trim() })
        }
        elseif ($text -notmatch '^\s') { $items.Add([pscustomobject]@{ Type = 'heading'; Key = $text; Value = '' }) }
        else { $items.Add([pscustomobject]@{ Type = 'note'; Key = $text.Trim(); Value = '' }) }
    }
    end { if ($items.Count) { New-ReportBlock -Kind kv -Items $items.ToArray() } }
}

function Show-Heading([string] $Text) { New-ReportBlock -Kind heading -Text $Text }

# Что за элемент пришёл в выводе раздела
function Get-OutputKind($Item) {
    if ($Item.PSObject.TypeNames -contains 'Report.Block') { return 'block' }
    if ($Item -is [System.Management.Automation.ErrorRecord]) { return 'error' }
    if ($Item -is [string] -or $Item -is [ValueType]) { return 'text' }
    # Format-Table/Format-List, если всё же попались: показываем как раньше, текстом
    if ($Item.GetType().FullName -like 'Microsoft.PowerShell.Commands.Internal.Format.*') { return 'format' }
    'object'
}

function ConvertTo-TableBlock($Objects) {
    $columns = @($Objects[0].PSObject.Properties | ForEach-Object Name)
    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($object in $Objects) { $rows.Add([string[]]@(foreach ($column in $columns) { Format-Cell $object.$column })) }
    New-ReportBlock -Kind table -Columns $columns -Rows $rows.ToArray()
}

# Вывод раздела в блоки. Подряд идущие объекты с одинаковым набором свойств собираются в одну таблицу,
# подряд идущие строки в один текстовый блок
function ConvertTo-ReportBlocks($Output) {
    $pendingObjects = New-Object System.Collections.Generic.List[object]
    $pendingLines = New-Object System.Collections.Generic.List[string]
    $pendingFormat = New-Object System.Collections.Generic.List[object]
    $pendingKind = ''

    function Complete-Pending {
        if ($pendingObjects.Count) { ConvertTo-TableBlock $pendingObjects.ToArray(); $pendingObjects.Clear() }
        if ($pendingLines.Count) {
            $lines = @(Remove-EdgeBlankLines $pendingLines.ToArray())
            if ($lines.Count) { New-ReportBlock -Kind text -Lines $lines }
            $pendingLines.Clear()
        }
        if ($pendingFormat.Count) { $pendingFormat.ToArray() | Out-String -Width 300 | Show-Raw; $pendingFormat.Clear() }
    }

    foreach ($item in $Output) {
        if ($null -eq $item) { continue }
        $kind = Get-OutputKind $item
        if ($kind -eq 'object') { $kind = 'object:' + (@($item.PSObject.Properties | ForEach-Object Name) -join '|') }
        if ($kind -ne $pendingKind) { Complete-Pending }
        $pendingKind = $kind

        switch -Wildcard ($kind) {
            'block'    { $item }
            'error'    { New-ReportBlock -Kind text -Lines "Ошибка: $item" -Tone error }
            'format'   { $pendingFormat.Add($item) }
            'text'     { foreach ($line in "$item" -split "`r?`n") { $pendingLines.Add($line) } }
            'object:*' { $pendingObjects.Add($item) }
        }
    }
    Complete-Pending
}

# netsh пишет UTF-8, а Windows PowerShell читает его в OEM-кодировке. Строки с кракозябрами перекодируем обратно
function Invoke-Netsh {
    $consoleEncoding = [Console]::OutputEncoding
    netsh @args 2>&1 | ForEach-Object { "$_" } | ForEach-Object {
        if ($_ -match '[╨╤]') { [Text.Encoding]::UTF8.GetString($consoleEncoding.GetBytes($_)) } else { $_ }
    }
}

function Limit-Text([string] $Text, [int] $MaxLength) {
    if ($Text.Length -gt $MaxLength) { $Text.Substring(0, $MaxLength) + '...' } else { $Text }
}

# HTTP-код и время ответа, напрямую, мимо любых прокси. Пример результата: "200 0.153s"
function Test-Url([string] $Url) {
    "$(curl.exe -sS --noproxy '*' -o NUL -w '%{http_code} %{time_total}s' --max-time 8 $Url 2>&1)"
}

# GET-запрос и разбор JSON. Proxy: адрес вида socks5h://127.0.0.1:10808, пусто = напрямую
function Get-JsonViaCurl([string] $Url, [string] $Proxy = '', [int] $TimeoutSec = 8) {
    $curlArgs = @('-sS', '--max-time', $TimeoutSec)
    if ($Proxy) { $curlArgs += @('-x', $Proxy) } else { $curlArgs += @('--noproxy', '*') }
    $output = @(curl.exe @curlArgs $Url 2>$null)
    try { ($output -join "`n") | ConvertFrom-Json } catch { $null }
}

# Ответ ipinfo.io одной строкой. Без -Full: IP без двух последних октетов и только страна, без города
function Format-IpInfo($Info, [switch] $Detailed) {
    if (-not $Info.ip) { return 'нет ответа' }
    if ($Detailed) { return "$($Info.ip) $($Info.country) $($Info.region) $($Info.city) $($Info.org)" }
    $ip = $Info.ip
    if ($ip -match '^(\d+\.\d+)\.\d+\.\d+$') { $ip = "$($Matches[1]).x.x" }
    elseif ($ip -match '^([0-9a-f]+:[0-9a-f]+):') { $ip = "$($Matches[1]):..." }
    "$ip $($Info.country) $($Info.org)"
}

#endregion


#region ============ Маскировка личных данных ============

# Применяется ко всему отчёту перед записью в файл
function Protect-Report([string] $Text) {
    # Ссылки подписок и ключи: vless://..., trojan://... -> vless://***
    $Text = $Text -replace '(?i)\b(vless|vmess|trojan|ss|ssr|hysteria2?|hy2|tuic|wireguard|wg|happ|hiddify|sing-box|clash|sub)://\S+', '${1}://***'
    # Логин и пароль в адресе: http://user:pass@host -> http://***@host, и то же без схемы: user:pass@host:port
    $Text = $Text -replace '(?i)\b([a-z][a-z0-9+.-]*://)[^/\s@]+@', '${1}***@'
    $Text = $Text -replace '(?<=[\s=;"''(])[^\s:@/=;"'']+:[^\s@/;"'']+@(?=[\w.\[\]-]+:\d)', '***@'
    # Путь и параметры в http(s)-ссылках, там бывают токены подписок: https://host/sub/abc?t=1 -> https://host/***
    $Text = $Text -replace '(?i)\b(https?://[^/\s?#''"<>]+)[/?#][^\s''"<>]*', '${1}/***'
    # Пароли, токены и ключи в виде "ключ=значение" или "ключ: значение"
    $Text = $Text -replace '(?i)\b(password|passwd|pwd|secret|token|api[-_]?key|private[-_]?key|pre[-_]?shared[-_]?key|psk|auth[-_]?str|uuid)(\s*[=:]\s*)[^\s,;]+', '${1}${2}***'

    # Имя пользователя в путях: C:\Users\Ivan\... -> C:\Users\<user>\...
    $Text = $Text -replace '(?im)(\\Users\\)(?!Public\\|Default\\|Default User\\|All Users\\)[^\\\r\n"]+?(?=\\|"|\s{2,}|\s*$)', '${1}<user>'
    # Имя пользователя и компьютера в остальном тексте. Общие имена вроде "user" не трогаем: они ничего не выдают
    if ($env:USERNAME.Length -ge 3 -and $env:USERNAME -notmatch '^(user|admin|administrator|администратор|пользователь)$') {
        $Text = $Text -replace "(?i)(?<!\w)$([regex]::Escape($env:USERNAME))(?!\w)", '<user>'
    }
    if ($env:COMPUTERNAME) {
        $Text = $Text -replace "(?i)(?<![\w-])$([regex]::Escape($env:COMPUTERNAME))(?![\w-])", '<pc>'
    }

    # MAC-адреса, BSSID и DUID: 6 и больше пар hex через дефис или двоеточие, а в route print через пробел
    $Text = $Text -replace '(?i)\b[0-9a-f]{2}([-:])(?:[0-9a-f]{2}\1){4,}[0-9a-f]{2}\b', 'XX${1}XX${1}XX${1}XX${1}XX${1}XX'
    $Text = $Text -replace '(?i)\b[0-9a-f]{2}(?: [0-9a-f]{2}){5}\b', 'XX XX XX XX XX XX'
    $Text
}

# Маскирует все строки блока отчёта: строки текста, ячейки таблиц, пары, подзаголовки.
# Строки текстовых блоков маскируются вместе, одним текстом, чтобы работали правила с привязкой к концу строки
function Protect-ReportBlock($Block) {
    if ($Block.Lines) { $Block.Lines = @((Protect-Report ($Block.Lines -join "`n")) -split "`n") }
    if ($Block.Text) { $Block.Text = Protect-Report $Block.Text }
    foreach ($item in @($Block.Items | Where-Object { $_ })) {
        $item.Key = Protect-Report $item.Key
        $item.Value = Protect-Report $item.Value
    }
    if ($Block.Rows) {
        $Block.Rows = @(foreach ($row in $Block.Rows) { , [string[]]@(foreach ($cell in $row) { Protect-Report $cell }) })
    }
}

# Домен: метки через точку, в конце буквы. Расширения файлов (config.yaml, xray.exe) доменами не считаем
$DomainPattern = '(?i)\b(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?!(?:yaml|yml|json|exe|dll|log|txt|go|dat|db|mmdb|metadb|conf|toml|ini|xml|js|rs|sys)\b)[a-z]{2,24}\b'
# Внутренние адреса и fake-ip TUN не прячем: они нужны для диагностики и ничего не выдают
$PrivateIpPattern = '^(0\.0\.0\.0|127\.|10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|198\.1[89]\.)'

# Для строк логов клиентов. UUID (это ключи VLESS/VMess) прячем всегда.
# Без -Full прячем ещё домены и внешние IP: иначе в отчёт попадает история посещений
function Protect-LogLine([string] $Line) {
    $Line = $Line -replace '(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b', '<uuid>'
    if ($Full) { return $Line }
    $Line = [regex]::Replace($Line, '\b\d{1,3}(?:\.\d{1,3}){3}\b', [Text.RegularExpressions.MatchEvaluator] {
        param($m) if ($m.Value -match $PrivateIpPattern) { $m.Value } else { '<ip>' }
    })
    [regex]::Replace($Line, $DomainPattern, [Text.RegularExpressions.MatchEvaluator] {
        param($m) if ($KeepDomains -contains $m.Value.ToLower()) { $m.Value } else { '<домен>' }
    })
}

# Убирает из строки лога время и случайные локальные порты, чтобы одинаковые сообщения схлопнулись
function Remove-LogNoise([string] $Line) {
    $Line = $Line -replace '^\[?\d{4}[-/.]\d\d[-/.]\d\d[T ][\d:.,]+(Z|[+-]\d\d:?\d\d)?\]?\s*', ''
    $Line = $Line -replace '^\[[\d\-: \.]+\]\s*', ''
    $Line = $Line -replace 'time="[^"]+"\s*', ''
    $Line -replace '(\d{1,3}(?:\.\d{1,3}){3}|<ip>):\d+', '${1}:port'
}

# Сводка по логу: таблица частых сообщений (топ-20, повторы схлопнуты) и последние 10 строк
function Get-LogSummary([string] $Path) {
    $lines = @(Get-Content $Path -Tail 500 -Encoding UTF8 -ErrorAction SilentlyContinue |
        Where-Object { $_.Trim() } | ForEach-Object { Protect-LogLine $_ })
    $lines | ForEach-Object { Remove-LogNoise $_ } |
        Group-Object -NoElement | Sort-Object Count -Descending | Select-Object -First 20 |
        ForEach-Object { [pscustomobject]@{ 'Повторов' = $_.Count; 'Частое сообщение' = Limit-Text $_.Name 250 } }
    'Последние 10 строк:'
    $lines | Select-Object -Last 10 | ForEach-Object { Limit-Text $_ 300 } | Show-Raw
}

# Из ipconfig /all убираем имя компьютера, DNS-суффиксы (по ним видна организация), MAC и DUID.
# Строка-продолжение (только отступ и значение) относится к предыдущему полю и убирается вместе с ним
function Remove-IpconfigIdentifiers($Lines) {
    $identifierPattern = '(?i)host name|имя компьютера|suffix|суффикс|physical address|физический адрес|iaid|duid'
    $dropping = $false
    foreach ($line in $Lines) {
        if ($line -match $identifierPattern) { $dropping = $true; continue }
        if ($dropping -and $line -match '^\s{20,}\S+\s*$') { continue }
        $dropping = $false
        $line
    }
}

#endregion


#region ============ Сбор данных ============

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    ([Security.Principal.WindowsPrincipal] $identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# Какие VPN-клиенты и ядра сейчас запущены
function Get-ClientProcessInfo {
    $processes = @(Get-Process | Where-Object Name -match $ClientPattern)
    $families = @(@(foreach ($family in $ClientFamilies) {
        if ($processes | Where-Object Name -match "^($($family.Process))") { $family.Name }
    }) | Sort-Object -Unique)
    $cores = @($processes | Where-Object { $CoreProcessNames -contains $_.Name })
    [pscustomobject]@{
        Processes       = $processes
        RunningFamilies = $families
        OrphanCoreNames = if ($cores.Count -and -not $families.Count) { @($cores | ForEach-Object Name | Sort-Object -Unique) } else { @() }
    }
}

# Слушающие TCP-порты от 1024 и выше, с именем процесса
function Get-ListeningPorts {
    $processNames = @{}
    Get-Process | ForEach-Object { $processNames[$_.Id] = $_.Name }
    Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue |
        Where-Object LocalPort -ge 1024 |
        Sort-Object LocalPort -Unique |
        Select-Object LocalAddress, LocalPort, @{ Name = 'Process'; Expression = { $processNames[[int]$_.OwningProcess] } }
}

# Порты VPN-клиентов, через которые можно проверить VPN насквозь
function Select-ClientProxyPorts($ListeningPorts) {
    $ListeningPorts | Where-Object {
        $_.Process -match $ClientPattern -and
        $_.Process -ne 'clash-verge' -and   # окно Clash Verge слушает свои служебные порты, это не прокси
        $_.LocalAddress -in '127.0.0.1', '0.0.0.0', '::', '::1'
    }
}

function Get-ProxySettings {
    $winHttp = @(Invoke-Netsh winhttp show proxy)
    [pscustomobject]@{
        WinInet      = Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings'
        WinHttp      = $winHttp
        WinHttpIsSet = ($winHttp -join ' ') -match ':\d{2,5}\b'
        Environment  = @(foreach ($scope in 'User', 'Machine') {
            foreach ($name in 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY') {
                $value = [Environment]::GetEnvironmentVariable($name, $scope)
                if ($value) { "$scope $name=$value" }
            }
        })
    }
}

# TUN/TAP-адаптеры VPN-клиентов и виртуальные адаптеры, которые мешают TUN
function Get-VirtualAdapterInfo {
    $tunNamePattern = 'tun|wintun|meta|mihomo|clash|tap-windows|wireguard|sing'
    $systemTunnelPattern = 'Teredo|6to4|IP-HTTPS|ISATAP'
    $adapters = @(Get-NetAdapter -ErrorAction SilentlyContinue)
    [pscustomobject]@{
        TunDevices   = @(Get-PnpDevice -Class Net -ErrorAction SilentlyContinue | Where-Object {
            $_.FriendlyName -match $tunNamePattern -and $_.FriendlyName -notmatch $systemTunnelPattern
        })
        TunAdaptersUp = @($adapters | Where-Object {
            $_.Status -eq 'Up' -and "$($_.Name) $($_.InterfaceDescription)" -match $tunNamePattern -and
            "$($_.Name) $($_.InterfaceDescription)" -notmatch $systemTunnelPattern
        })
        VmAdaptersUp = @($adapters | Where-Object {
            $_.Status -eq 'Up' -and $_.InterfaceDescription -match 'VirtualBox|Hyper-V|VMware'
        })
    }
}

function Find-ClashVergeExeDir {
    $process = Get-Process clash-verge -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($process.Path) { return Split-Path $process.Path }
    $uninstall = Get-ItemProperty $UninstallKeys -ErrorAction SilentlyContinue |
        Where-Object DisplayName -match '^Clash Verge' | Select-Object -First 1
    if ($uninstall.InstallLocation) { return $uninstall.InstallLocation.Trim('"') }
    if ($uninstall.DisplayIcon) { return Split-Path ($uninstall.DisplayIcon -replace '"', '' -replace ',\d+$', '') }
    "$env:ProgramFiles\Clash Verge"
}

# Мини-разбор profiles.yaml: только uid, тип и имя профиля и какой выбран. Ссылки подписок не читаем
function Get-ClashVergeProfiles([string] $Path) {
    if (-not (Test-Path $Path)) { return }
    $currentUid = $null
    $item = $null
    $items = New-Object System.Collections.Generic.List[object]
    foreach ($line in Get-Content $Path -Encoding UTF8) {
        if ($line -match '^current:\s*(\S+)') { $currentUid = $Matches[1] }
        elseif ($line -match '^\s*-\s+uid:\s*(\S+)') {
            $item = [pscustomobject]@{ Uid = $Matches[1]; Type = ''; Name = ''; Current = $false }
            $items.Add($item)
        }
        elseif ($item -and -not $item.Type -and $line -match '^\s+type:\s*(\S+)') { $item.Type = $Matches[1] }
        elseif ($item -and -not $item.Name -and $line -match '^\s+name:\s*(.+)$') { $item.Name = $Matches[1].Trim().Trim('"', "'") }
    }
    foreach ($entry in $items) { $entry.Current = ($entry.Uid -eq $currentUid) }
    $items
}

# Строки config.yaml только из разрешённых разделов, и в них ничего похожего на секреты
function Select-ClashConfigSafeLines([string] $Path) {
    $insideAllowedKey = $false
    foreach ($line in Get-Content $Path -Encoding UTF8) {
        if ($line -match '^([A-Za-z][\w-]*):') { $insideAllowedKey = $ClashConfigAllowedKeys -contains $Matches[1] }
        if ($insideAllowedKey -and $line -notmatch '(?i)secret|pass|token|key|uuid|auth') { $line }
    }
}

function Get-ClashVergeState {
    $exeDir = Find-ClashVergeExeDir
    $exePath = Join-Path $exeDir 'clash-verge.exe'
    $installed = Test-Path $exePath
    $settingsPath = "$ClashVergeDataDir\verge.yaml"
    $settings = @(if (Test-Path $settingsPath) { Get-Content $settingsPath -Encoding UTF8 })
    $profiles = @(Get-ClashVergeProfiles "$ClashVergeDataDir\profiles.yaml")
    $logs = @(Get-ChildItem "$ClashVergeDataDir\logs" -Recurse -Filter *.log -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 2)
    [pscustomobject]@{
        Installed       = $installed
        Version         = if ($installed) { (Get-Item $exePath).VersionInfo.ProductVersion } else { '' }
        # Ядро не запускаем: версия из свойств файла и дата файла
        Cores           = @(if ($installed) {
            Get-ChildItem $exeDir -Filter 'verge-mihomo*.exe' -ErrorAction SilentlyContinue | ForEach-Object {
                "$($_.Name): версия $($_.VersionInfo.ProductVersion), файл от $($_.LastWriteTime.ToString('yyyy-MM-dd'))"
            }
        })
        Services        = @(Get-Service -ErrorAction SilentlyContinue | Where-Object Name -match 'clash|verge|mihomo')
        Settings        = $settings
        TunEnabled      = [bool]($settings -match '^\s*enable_tun_mode:\s*true')
        Profiles        = $profiles
        RemoteProfiles  = @($profiles | Where-Object Type -eq 'remote')
        # Сервер 0.0.0.0 в логах: так выглядит заглушка у неактивной подписки
        StubServerError = [bool]($logs.Count -and (Select-String -Path ($logs | ForEach-Object FullName) -Pattern 'error: 0\.0\.0\.0:\d+ connect' -Quiet))
    }
}

function Get-DnsState {
    $google  = @(Resolve-DnsName google.com -Type A -DnsOnly -ErrorAction SilentlyContinue | Where-Object IPAddress)
    $youtube = @(Resolve-DnsName youtube.com -Type A -DnsOnly -ErrorAction SilentlyContinue | Where-Object IPAddress)
    [pscustomobject]@{
        GoogleIps       = @($google | ForEach-Object IPAddress)
        YoutubeResolves = [bool]$youtube.Count
        # Активные строки hosts, кроме тех, что добавляет Docker
        Hosts           = @(Get-Content "$env:windir\System32\drivers\etc\hosts" -ErrorAction SilentlyContinue | Where-Object {
            $_.Trim() -and $_ -notmatch '^\s*#' -and $_ -notmatch '\.docker\.internal\b'
        })
        Nrpt            = @(Get-DnsClientNrptPolicy -ErrorAction SilentlyContinue)
    }
}

# Расхождение часов с реальным временем в секундах, по заголовку Date ответа сайта. $null, если сверить не удалось
function Get-ClockSkewSeconds {
    foreach ($url in 'https://ya.ru', 'https://www.google.com') {
        $dateHeader = @(curl.exe -sSI --noproxy '*' --max-time 8 $url 2>$null) | Where-Object { $_ -match '^date:\s*(.+)$' } | Select-Object -First 1
        if ($dateHeader -match '^date:\s*(.+)$') {
            try {
                $serverTime = [DateTimeOffset]::Parse($Matches[1].Trim(), [Globalization.CultureInfo]::InvariantCulture)
                return [int]((Get-Date).ToUniversalTime() - $serverTime.UtcDateTime).TotalSeconds
            } catch {}
        }
    }
    $null
}

function Get-DirectConnectivity {
    [pscustomobject]@{
        YaRu       = Test-Url 'https://ya.ru'
        GitHubRaw  = Test-Url 'https://raw.githubusercontent.com'
        ExternalIp = Get-JsonViaCurl $IpInfoUrl
    }
}

# VPN насквозь: запрос к ipinfo.io через каждый локальный порт клиента (не больше 6 портов).
# Здесь виден IP VPN-сервера, а не пользователя, поэтому он не маскируется
function Test-ClientProxyPorts($Ports) {
    foreach ($port in @($Ports | Select-Object -First 6)) {
        $result = $null
        $country = $null
        foreach ($scheme in 'socks5h', 'http') {
            $info = Get-JsonViaCurl $IpInfoUrl -Proxy "${scheme}://127.0.0.1:$($port.LocalPort)" -TimeoutSec 6
            if ($info.ip) {
                $result = "$($info.ip) $($info.country) $($info.org) (через $scheme)"
                $country = $info.country
                break
            }
        }
        if (-not $result) { $result = 'не ответил (это не прокси-порт или VPN не работает)' }
        [pscustomobject]@{ Port = $port.LocalPort; Process = $port.Process; Ok = [bool]$country; Country = $country; Result = $result }
    }
}

# Доступность VPN-сервера: TCP-соединение и ход TLS-рукопожатия по выводу curl
function Test-VpnServer([string] $Address) {
    if ($Address -match '^(.+):(\d+)$') { $hostName = $Matches[1]; $port = [int]$Matches[2] }
    else { $hostName = $Address; $port = 443 }
    $tcpOk = $false
    $client = New-Object Net.Sockets.TcpClient
    try { $tcpOk = $client.ConnectAsync($hostName, $port).Wait(5000) } catch {}
    $client.Close()
    [pscustomobject]@{
        Address  = "${hostName}:$port"
        Host     = $hostName
        TcpOk    = $tcpOk
        TlsLines = @(curl.exe -skv --noproxy '*' --max-time 8 -o NUL "https://${hostName}:$port" 2>&1 | ForEach-Object { "$_" } |
            Where-Object { $_ -match 'Connected to|SSL connection|TLS|reset|timed out|refused|Could not' } | Select-Object -First 10)
    }
}

function Get-SecurityState {
    $threats = @(Get-MpThreatDetection -ErrorAction SilentlyContinue)
    $antivirusNames = @(Get-CimInstance -Namespace root/SecurityCenter2 AntiVirusProduct -ErrorAction SilentlyContinue | ForEach-Object displayName)
    [pscustomobject]@{
        Threats        = $threats
        ClientThreats  = @($threats | Where-Object { "$($_.Resources)" -match $ClientPattern })
        Antivirus      = $antivirusNames
        ThirdPartyAv   = @($antivirusNames | Where-Object { $_ -notmatch 'Defender' })
        OperaInstalled = Test-Path "$env:LOCALAPPDATA\Programs\Opera*"
    }
}

# Имя, версия и право на прокси из manifest.json расширения Chromium. Имя вида __MSG_x__ ищем в _locales
function Get-ChromiumExtensionInfo([string] $ManifestPath) {
    $manifest = Get-Content $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $dir = Split-Path $ManifestPath
    $name = "$($manifest.name)"
    if ($name -match '^__MSG_(.+)__$') {
        $messageKey = $Matches[1]
        foreach ($locale in @(@($manifest.default_locale, 'ru', 'en') | Where-Object { $_ })) {
            $messagesPath = Join-Path $dir "_locales\$locale\messages.json"
            if (-not (Test-Path $messagesPath)) { continue }
            try {
                $message = (Get-Content $messagesPath -Raw -Encoding UTF8 | ConvertFrom-Json).PSObject.Properties |
                    Where-Object { $_.Name -eq $messageKey } | Select-Object -First 1
            } catch { $message = $null }
            if ($message) { $name = $message.Value.message; break }
        }
    }
    $permissions = @($manifest.permissions) + @($manifest.optional_permissions)
    [pscustomobject]@{
        Name    = $name
        Proxy   = $permissions -contains 'proxy'
        Version = $manifest.version
        Id      = Split-Path (Split-Path $dir) -Leaf   # путь: Extensions\<id>\<версия>\manifest.json
    }
}

# Расширения браузера на Chromium во всех профилях: <профиль>\Extensions\<id>\<версия>\manifest.json
function Get-ChromiumExtensions([string] $UserDataDir) {
    Get-ChildItem $UserDataDir -Directory -Recurse -Depth 2 -Filter Extensions -ErrorAction SilentlyContinue | ForEach-Object {
        Get-ChildItem "$($_.FullName)\*\*\manifest.json" -File -ErrorAction SilentlyContinue | ForEach-Object {
            try { Get-ChromiumExtensionInfo $_.FullName } catch {}
        }
    }
}

# Расширения Firefox во всех профилях: список в <профиль>\extensions.json.
# Встроенные и системные дополнения Mozilla (location app-builtin, app-system-*) пропускаем
function Get-FirefoxExtensions([string] $ProfilesDir) {
    Get-ChildItem $ProfilesDir -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        $listPath = Join-Path $_.FullName 'extensions.json'
        if (-not (Test-Path $listPath)) { return }
        try { $list = Get-Content $listPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { return }
        $list.addons | Where-Object { $_.type -eq 'extension' -and $_.location -notmatch '^app-(builtin|system)' } | ForEach-Object {
            $permissions = @($_.userPermissions.permissions) + @($_.optionalPermissions.permissions)
            [pscustomobject]@{
                Name    = if ($_.defaultLocale.name) { $_.defaultLocale.name } else { $_.id }
                Proxy   = $permissions -contains 'proxy'
                Version = $_.version
                Id      = $_.id
            }
        }
    }
}

function Get-BrowserExtensions {
    foreach ($browser in $BrowserProfileRoots.Keys) {
        $location = $BrowserProfileRoots[$browser]
        if (-not (Test-Path $location.Path)) { continue }
        $extensions = if ($location.Engine -eq 'firefox') { Get-FirefoxExtensions $location.Path } else { Get-ChromiumExtensions $location.Path }
        foreach ($extension in $extensions) {
            $extension | Add-Member -NotePropertyName Browser -NotePropertyValue $browser -PassThru
        }
    }
}

# Установленные браузеры: зарегистрированные в Windows и те, у которых на диске есть только профиль.
# Каждому браузеру проставляется отметка из $BrowserWarnings, если она есть
function Get-InstalledBrowsers {
    $registered = @(foreach ($root in $BrowserRegistryRoots) {
        Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object {
            $name = $_.GetValue('')
            if (-not $name) { $name = $_.PSChildName }
            $command = (Get-ItemProperty "$($_.PSPath)\shell\open\command" -ErrorAction SilentlyContinue).'(default)'
            $exePath = if ("$command" -match '^\s*"?([^"]+?\.exe)') { $Matches[1] } else { '' }
            [pscustomobject]@{
                Name    = $name
                Version = if ($exePath -and (Test-Path $exePath)) { (Get-Item $exePath).VersionInfo.ProductVersion } else { '' }
                Source  = 'зарегистрирован'
                Path    = $exePath
            }
        }
    })
    $registered = @($registered | Sort-Object Name -Unique)

    # Профиль браузера есть, а в реестре он не зарегистрирован: портативная версия или остатки после удаления
    $profileOnly = @(foreach ($browser in $BrowserProfileRoots.Keys) {
        $profilePath = $BrowserProfileRoots[$browser].Path
        if (-not (Test-Path $profilePath)) { continue }
        if ($registered | Where-Object { $_.Name -match [regex]::Escape($browser) }) { continue }
        [pscustomobject]@{ Name = $browser; Version = ''; Source = 'только профиль на диске'; Path = $profilePath }
    })

    foreach ($browser in $registered + $profileOnly) {
        $warning = $BrowserWarnings | Where-Object { "$($browser.Name) $($browser.Path)" -match $_.Pattern } | Select-Object -First 1
        $browser | Add-Member -NotePropertyName Warning -NotePropertyValue "$($warning.Label)" -PassThru
    }
}

# exe-файлы клиентов в профиле, Program Files, ProgramData и нестандартных папках в корне C:\ (C:\Tools, C:\VPN...)
function Find-ClientExecutables {
    $roots = @($env:USERPROFILE, [Environment]::GetFolderPath('Desktop'), $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData)
    $roots += @(Get-ChildItem C:\ -Directory -ErrorAction SilentlyContinue |
        Where-Object Name -notmatch '^(Windows|Users|Program Files.*|ProgramData|\$.*)$' | ForEach-Object FullName)
    $roots = @($roots | Where-Object { $_ -and (Test-Path $_) } | Sort-Object -Unique)
    Get-ChildItem $roots -Filter *.exe -Recurse -Depth 4 -File -ErrorAction SilentlyContinue |
        Where-Object Name -match $ClientPattern | Sort-Object FullName -Unique
}

# Значения раздела политик и его подразделов. OnlyRelevant: только то, что касается прокси, DNS и расширений
function Get-PolicyValues([string] $Key, [bool] $OnlyRelevant) {
    Show-Heading $Key
    (Get-ItemProperty $Key).PSObject.Properties | Where-Object { $_.Name -notlike 'PS*' } | ForEach-Object {
        if (-not $OnlyRelevant -or $_.Name -match $PolicyRelevantPattern) {
            [pscustomobject]@{ 'Параметр' = $_.Name; 'Значение' = "$($_.Value)" }
        }
    }
    foreach ($subKey in @(Get-ChildItem $Key -ErrorAction SilentlyContinue)) {
        if ($OnlyRelevant -and $subKey.PSChildName -notmatch $PolicyRelevantPattern) { continue }
        $subKey.GetValueNames() | ForEach-Object {
            [pscustomobject]@{ 'Параметр' = "$($subKey.PSChildName)\$_"; 'Значение' = "$($subKey.GetValue($_))" }
        }
    }
}

#endregion


#region ============ Правила: из собранных данных получаем сводку ============

# [!] = стоит разобраться, [i] = к сведению
function Get-Findings($Data) {
    $problems = New-Object System.Collections.Generic.List[string]
    $notes = New-Object System.Collections.Generic.List[string]
    function Add-Problem([string] $Text) { $problems.Add("[!] $Text") }
    function Add-Note([string] $Text) { $notes.Add("[i] $Text") }

    # --- права ---
    if (-not $Data.IsAdmin) { Add-Problem 'Запущено НЕ от администратора: разделы Defender и часть фаервола будут пустыми' }

    # --- клиенты ---
    $running = $Data.Clients.RunningFamilies
    if ($running.Count -gt 1) { Add-Problem "Одновременно запущены: $($running -join ', '). Они будут конфликтовать" }
    elseif ($running.Count -eq 1) { Add-Note "Запущен: $($running[0])" }
    if ($Data.Clients.OrphanCoreNames.Count) { Add-Problem "Висит ядро без клиента: $($Data.Clients.OrphanCoreNames -join ', ')" }

    # --- прокси ---
    $winInet = $Data.Proxy.WinInet
    if ($winInet.ProxyEnable -eq 1) {
        if ($winInet.ProxyServer -match ':(\d+)') {
            $proxyPort = [int]$Matches[1]
            $owner = ($Data.Listening | Where-Object LocalPort -eq $proxyPort | Select-Object -First 1).Process
            if ($owner) { Add-Note "Системный прокси включён: $($winInet.ProxyServer), порт слушает $owner" }
            else { Add-Problem "Системный прокси включён ($($winInet.ProxyServer)), но порт $proxyPort никто не слушает: браузеры будут без интернета" }
        }
        else { Add-Problem "Системный прокси включён: $($winInet.ProxyServer)" }
    }
    if ($winInet.AutoConfigURL) { Add-Problem "Задан PAC-скрипт прокси: $($winInet.AutoConfigURL)" }
    if ($Data.Proxy.WinHttpIsSet) { Add-Problem 'Задан прокси WinHTTP (см. раздел «Прокси WinHTTP»)' }
    if ($Data.Proxy.Environment.Count) { Add-Problem "Прокси в переменных окружения: $($Data.Proxy.Environment -join '; ')" }

    # --- адаптеры ---
    $ghosts = @($Data.Adapters.TunDevices | Where-Object Status -ne 'OK' | ForEach-Object FriendlyName | Sort-Object -Unique)
    if ($ghosts.Count) { Add-Problem "Призраки TUN/VPN-адаптеров: $($ghosts -join ', ')" }
    if ($Data.Adapters.VmAdaptersUp.Count) {
        Add-Note 'Включены виртуальные адаптеры (VirtualBox/Hyper-V/VMware). Если TUN пишет «get empty name», попробовать их отключить'
    }

    # --- Clash Verge ---
    $clash = $Data.ClashVerge
    if ($clash.RemoteProfiles.Count -gt 1) {
        $names = $clash.RemoteProfiles | ForEach-Object { if ($_.Current) { "$($_.Name) [текущая]" } else { $_.Name } }
        Add-Note "Clash: подписок несколько ($($names -join ', ')). Проверить, что выбрана нужная"
    }
    if ($clash.Installed -and -not $clash.Services.Count) {
        if ($clash.TunEnabled) { Add-Problem 'Clash Verge: TUN включён, но служба не установлена, TUN не заработает (Настройки → Сервисный режим → Установить)' }
        else { Add-Note 'Clash Verge: служба не установлена (нужна только для TUN)' }
    }
    $clash.Services | Where-Object Status -ne 'Running' | ForEach-Object { Add-Problem "Служба $($_.Name) установлена, но не запущена ($($_.Status))" }
    if ($clash.StubServerError) { Add-Problem 'Clash: выбранный сервер ведёт на 0.0.0.0 (заглушка). Выбран не тот профиль, либо подписка неактивна' }

    # --- DNS, hosts ---
    $dns = $Data.Dns
    if (-not $dns.GoogleIps.Count) { Add-Problem 'Системный DNS не резолвит даже google.com' }
    elseif (($dns.GoogleIps -join ' ') -match '\b198\.1[89]\.') { Add-Note 'google.com резолвится в 198.18.x.x: работает fake-ip от TUN (или это его остатки, если VPN выключен)' }
    if (-not $dns.YoutubeResolves) { Add-Note 'Системный DNS не резолвит youtube.com (блокировка у провайдера или роутера; через VPN это не мешает)' }
    if ($dns.Hosts.Count) { Add-Problem "В hosts есть записи: $($dns.Hosts.Count) шт. (см. раздел hosts)" }
    if ($dns.Nrpt.Count) { Add-Problem 'Есть NRPT-правила DNS (часто остаются от VPN)' }

    # --- время ---
    if ($null -ne $Data.ClockSkew -and [math]::Abs($Data.ClockSkew) -gt 60) {
        Add-Problem "Часы расходятся с реальным временем на $($Data.ClockSkew) с: VMess/Reality могут не работать"
    }

    # --- интернет напрямую ---
    $direct = $Data.Direct
    if ($direct.YaRu -notmatch '^[23]\d\d ') { Add-Problem "Нет доступа к ya.ru ($($direct.YaRu)): проблема в сети, а не в VPN" }
    if ($direct.GitHubRaw -notmatch '^[2-4]\d\d ') { Add-Note "raw.githubusercontent.com недоступен ($($direct.GitHubRaw)): обновления Clash и списки правил будут падать без прокси" }
    $externalIp = $direct.ExternalIp
    if ($externalIp.country -and $externalIp.country -ne 'RU') {
        if ($Data.Adapters.TunAdaptersUp.Count) { Add-Note "Весь трафик системы идёт через VPN (TUN): $(Format-IpInfo $externalIp)" }
        else { Add-Note "Внешний IP без прокси не российский ($(Format-IpInfo $externalIp)): пользователь за границей, либо VPN работает на роутере или через неизвестный скрипту клиент" }
    }

    # --- VPN насквозь ---
    $working = @($Data.EndToEnd | Where-Object Ok)
    if ($working.Count) {
        foreach ($check in $working) {
            if ($check.Country -eq 'RU') { Add-Note "Через порт $($check.Port) ($($check.Process)) ipinfo.io видит российский IP: $($check.Result). Норма, если в маршрутизации VPN сайты проверки IP идут напрямую" }
            else { Add-Note "VPN работает через порт $($check.Port) ($($check.Process)): $($check.Result)" }
        }
    }
    elseif ($Data.EndToEnd.Count) { Add-Problem 'Клиент запущен, но через его порты в интернет не выйти: смотреть подписку, сервер, логи' }
    elseif (-not $running.Count) { Add-Note 'Ни один VPN-клиент сейчас не запущен, проверка VPN насквозь пропущена' }

    # --- сервер ---
    if ($Data.ServerCheck -and -not $Data.ServerCheck.TcpOk) { Add-Problem "До сервера $($Data.ServerCheck.Address) не проходит TCP: сервер лежит или заблокирован" }

    # --- защита, браузеры ---
    $security = $Data.Security
    if ($security.ClientThreats.Count) { Add-Problem 'Defender удалял файлы VPN-клиентов (см. раздел «Defender: угрозы»)' }
    if ($security.ThirdPartyAv.Count) { Add-Note "Сторонний антивирус: $($security.ThirdPartyAv -join ', '). Проверить, не включены ли у него проверка HTTPS или свой VPN" }
    if ($security.OperaInstalled) { Add-Note 'Установлена Opera: у неё есть встроенный VPN, его не держать включённым вместе с клиентом' }
    $Data.Browsers | Where-Object Warning | ForEach-Object { Add-Problem "Браузер $($_.Name): $($_.Warning)" }
    $proxyExtensions = @($Data.Extensions | Where-Object Proxy | ForEach-Object { "$($_.Name) ($($_.Browser))" } | Sort-Object -Unique)
    if ($proxyExtensions.Count) { Add-Problem "Расширения браузера с доступом к прокси: $($proxyExtensions -join '; ')" }

    $problems
    $notes
}

#endregion


#region ============ HTML-отчёт ============

function ConvertTo-HtmlText([string] $Text) { [Net.WebUtility]::HtmlEncode($Text) }

# Плитка «коротко о главном». State: ok (зелёная), warn (жёлтая), bad (красная), пусто (нейтральная)
function New-Tile([string] $Label, [string] $Value, [string] $State = '') {
    [pscustomobject]@{ Label = $Label; Value = $Value; State = $State }
}

function Get-SummaryTiles($Data) {
    New-Tile 'Windows' "$($Data.Os.Caption) $($Data.Os.Version)"

    $running = $Data.Clients.RunningFamilies
    if ($running.Count -gt 1) { New-Tile 'VPN-клиент' ($running -join ', ') 'bad' }
    elseif ($running.Count -eq 1) { New-Tile 'VPN-клиент' $running[0] 'ok' }
    else { New-Tile 'VPN-клиент' 'не запущен' }

    $working = @($Data.EndToEnd | Where-Object Ok)
    if ($working.Count) { New-Tile 'VPN насквозь' "работает: $($working[0].Country), порт $($working[0].Port)" 'ok' }
    elseif ($Data.EndToEnd.Count) { New-Tile 'VPN насквозь' 'не работает' 'bad' }
    else { New-Tile 'VPN насквозь' 'не проверялось' }

    New-Tile 'Внешний IP напрямую' (Format-IpInfo $Data.Direct.ExternalIp -Detailed:$Full)

    $winInet = $Data.Proxy.WinInet
    if ($winInet.ProxyEnable -eq 1) { New-Tile 'Системный прокси' $winInet.ProxyServer } else { New-Tile 'Системный прокси' 'выключен' }

    if ($null -eq $Data.ClockSkew) { New-Tile 'Часы' 'сверить не удалось' 'warn' }
    elseif ([math]::Abs($Data.ClockSkew) -gt 60) { New-Tile 'Часы' "расходятся на $($Data.ClockSkew) с" 'bad' }
    else { New-Tile 'Часы' 'точные' 'ok' }

    if ($Data.IsAdmin) { New-Tile 'Права' 'администратор' 'ok' } else { New-Tile 'Права' 'обычный пользователь' 'warn' }
}

# Статусы в ячейках и значениях показываются цветной меткой: ok (зелёная), bad (красная), muted (серая)
function Get-ValueTone([string] $Value) {
    if ($Value -cmatch 'ОПАСНОСТЬ' -or $Value -match '^(Error|Degraded|Failed|есть доступ|нет соединения)$|^curl:|^(000|5\d\d) ') { return 'bad' }
    if ($Value -match '^(OK|Up|Running|Connected|True|да|включён)$|^[23]\d\d [\d.,]+s$') { return 'ok' }
    if ($Value -match '^(Down|Disconnected|Disabled|Stopped|False|нет|выключен|Unknown|NotPresent)$') { return 'muted' }
    ''
}

function ConvertTo-ValueHtml([string] $Value) {
    $tone = Get-ValueTone $Value
    if ($tone) { "<span class=""pill $tone"">$(ConvertTo-HtmlText $Value)</span>" } else { ConvertTo-HtmlText $Value }
}

# HTML одного блока раздела
function ConvertTo-BlockHtml($Block) {
    switch ($Block.Kind) {
        'heading' { "<h4 class=""block-head"">$(ConvertTo-HtmlText $Block.Text)</h4>" }
        'raw'     { "<pre class=""raw"">$(ConvertTo-HtmlText ($Block.Lines -join "`n"))</pre>" }
        'text' {
            $class = if ($Block.Tone -eq 'error') { 'lines error' } else { 'lines' }
            $lines = ($Block.Lines | ForEach-Object { "<div>$(ConvertTo-HtmlText $_)</div>" }) -join ''
            "<div class=""$class"">$lines</div>"
        }
        'kv' {
            $cells = foreach ($item in $Block.Items) {
                if ($item.Type -eq 'heading') { "<div class=""kv-head"">$(ConvertTo-HtmlText $item.Key)</div>" }
                elseif ($item.Type -eq 'note') { "<div class=""kv-note"">$(ConvertTo-HtmlText $item.Key)</div>" }
                else { "<div class=""k"">$(ConvertTo-HtmlText $item.Key)</div><div class=""v"">$(ConvertTo-ValueHtml $item.Value)</div>" }
            }
            "<div class=""kv"">$($cells -join '')</div>"
        }
        'table' {
            $head = ($Block.Columns | ForEach-Object { "<th>$(ConvertTo-HtmlText $_)</th>" }) -join ''
            $body = ($Block.Rows | ForEach-Object {
                '<tr>' + (($_ | ForEach-Object { "<td>$(ConvertTo-ValueHtml $_)</td>" }) -join '') + '</tr>'
            }) -join ''
            "<div class=""table-wrap""><table><thead><tr>$head</tr></thead><tbody>$body</tbody></table></div>"
        }
    }
}

# Сколько полезных строк в блоке: для подписи «строк: N» в заголовке раздела
function Measure-Block($Block) {
    switch ($Block.Kind) {
        'table'   { @($Block.Rows).Count }
        'kv'      { @($Block.Items | Where-Object Type -eq 'pair').Count }
        'heading' { 0 }
        default   { @($Block.Lines | Where-Object { "$_".Trim() }).Count }
    }
}

# Собирает страницу: шапка, навигация по группам, сводка с плитками, разделы-раскрывашки.
# Весь текст на входе уже замаскирован, здесь он только экранируется для HTML
function New-HtmlReport([string] $Title, [string[]] $Meta, [string] $Privacy, $Tiles, [string[]] $Findings, $Sections) {
    $groups = @($Sections | Group-Object Group)
    $problemCount = @($Findings | Where-Object { $_.StartsWith('[!]') }).Count
    $noteCount = $Findings.Count - $problemCount
    $html = New-Object System.Collections.Generic.List[string]

    $html.Add("<header><h1>$(ConvertTo-HtmlText $Title)</h1>")
    foreach ($line in $Meta) { $html.Add("<div class=""meta"">$(ConvertTo-HtmlText $line)</div>") }
    $html.Add("<div class=""privacy"">$(ConvertTo-HtmlText $Privacy)</div></header>")

    $html.Add('<nav><a href="#summary">Сводка</a>')
    for ($i = 0; $i -lt $groups.Count; $i++) { $html.Add("<a href=""#g$i"">$(ConvertTo-HtmlText $groups[$i].Name)</a>") }
    $html.Add('<span class="spacer"></span>')
    $html.Add('<button type="button" data-action="expand">Развернуть всё</button>')
    $html.Add('<button type="button" data-action="collapse">Свернуть всё</button>')
    $html.Add('<button type="button" data-action="copy">Копировать текстом</button></nav>')

    $html.Add('<section id="summary"><h2 class="group">Сводка')
    $html.Add("<span class=""chip bad"" title=""Стоит разобраться"">! $problemCount</span><span class=""chip info"" title=""К сведению"">i $noteCount</span></h2>")
    $html.Add('<div class="tiles">')
    foreach ($tile in $Tiles) {
        $html.Add("<div class=""tile $($tile.State)""><div class=""label"">$(ConvertTo-HtmlText $tile.Label)</div><div class=""value"">$(ConvertTo-HtmlText $tile.Value)</div></div>")
    }
    $html.Add('</div>')
    if ($Findings.Count) {
        $html.Add('<ul class="findings">')
        foreach ($finding in $Findings) {
            if ($finding.StartsWith('[!]')) { $class = 'bad'; $mark = '!' } else { $class = 'info'; $mark = 'i' }
            $html.Add("<li class=""$class""><span class=""mark"">$mark</span><span class=""text"">$(ConvertTo-HtmlText $finding.Substring(4))</span></li>")
        }
        $html.Add('</ul>')
    }
    else { $html.Add('<p class="muted">Явных проблем не найдено</p>') }
    $html.Add('</section>')

    for ($i = 0; $i -lt $groups.Count; $i++) {
        $html.Add("<section id=""g$i""><h2 class=""group"">$(ConvertTo-HtmlText $groups[$i].Name)</h2>")
        foreach ($section in $groups[$i].Group) {
            $lineCount = [int](@($section.Blocks | ForEach-Object { Measure-Block $_ }) | Measure-Object -Sum).Sum
            if ($lineCount) {
                $class = ''
                $hint = "строк: $lineCount"
                $body = ($section.Blocks | ForEach-Object { ConvertTo-BlockHtml $_ }) -join "`n"
            }
            else {
                $class = ' class="empty"'
                $hint = 'пусто'
                $body = '<div class="lines muted"><div>Пусто</div></div>'
            }
            $html.Add("<details$class><summary><span class=""title"">$(ConvertTo-HtmlText $section.Title)</span><span class=""hint"">$hint</span></summary><div class=""section-body"">$body</div></details>")
        }
        $html.Add('</section>')
    }

    $HtmlTemplate.Replace('{{TITLE}}', (ConvertTo-HtmlText $Title)).Replace('{{BODY}}', ($html -join "`n"))
}

# Шаблон страницы. Стили и скрипт кнопок внутри файла, внешних ссылок нет
$HtmlTemplate = @'
<!doctype html>
<html lang="ru">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{{TITLE}}</title>
<style>
:root {
  --bg: #f5f6f8; --surface: #ffffff; --surface-2: #f0f2f5; --text: #1b2230; --muted: #5d6878;
  --border: #dce1e7; --accent: #2b63d9;
  --bad: #c53030; --bad-bg: #fdeded; --warn: #b7791f; --warn-bg: #fdf6e3;
  --info: #2b63d9; --info-bg: #eaf1fd; --ok: #1d7f47; --ok-bg: #e6f5ec;
  --mono: "Cascadia Mono", Consolas, "Courier New", monospace;
}
@media (prefers-color-scheme: dark) {
  :root {
    --bg: #10141a; --surface: #171c24; --surface-2: #1e242e; --text: #e2e7ee; --muted: #8e99a8;
    --border: #2a323e; --accent: #6f9ff7;
    --bad: #ff7d7d; --bad-bg: #3a1c1f; --warn: #f0c05a; --warn-bg: #352a14;
    --info: #7ea8ff; --info-bg: #1b2640; --ok: #5fcf8e; --ok-bg: #15301f;
  }
}
* { box-sizing: border-box; }
html { scroll-behavior: smooth; }
body { margin: 0; background: var(--bg); color: var(--text); font: 15px/1.5 "Segoe UI", system-ui, sans-serif; }
.page { max-width: 1120px; margin: 0 auto; padding: 28px 16px 64px; }
h1 { margin: 0 0 6px; font-size: 26px; font-weight: 650; }
.meta { color: var(--muted); font-size: 14px; }
.privacy { margin-top: 12px; padding: 10px 14px; border-radius: 8px; background: var(--surface-2); color: var(--muted); font-size: 13px; }
nav { position: sticky; top: 0; z-index: 5; display: flex; flex-wrap: wrap; align-items: center; gap: 6px;
  margin: 20px 0 8px; padding: 10px 0; background: var(--bg); border-bottom: 1px solid var(--border); }
nav a, nav button { padding: 4px 11px; border-radius: 999px; border: 1px solid var(--border); background: var(--surface);
  color: var(--accent); font: inherit; font-size: 13px; text-decoration: none; cursor: pointer; }
nav a:hover, nav button:hover { border-color: var(--accent); }
nav button { color: var(--text); }
.spacer { flex: 1; }
h2.group { display: flex; align-items: center; gap: 8px; margin: 34px 0 12px; font-size: 19px; scroll-margin-top: 64px; }
section:first-of-type h2.group { margin-top: 18px; }
.chip { padding: 1px 9px; border-radius: 999px; font-size: 13px; font-weight: 600; }
.chip.bad { background: var(--bad-bg); color: var(--bad); }
.chip.info { background: var(--info-bg); color: var(--info); }
.tiles { display: grid; grid-template-columns: repeat(auto-fill, minmax(210px, 1fr)); gap: 10px; margin-bottom: 16px; }
.tile { padding: 12px 14px; border-radius: 10px; border: 1px solid var(--border); border-top: 3px solid var(--border); background: var(--surface); }
.tile.ok { border-top-color: var(--ok); }
.tile.warn { border-top-color: var(--warn); }
.tile.bad { border-top-color: var(--bad); }
.tile .label { color: var(--muted); font-size: 12px; text-transform: uppercase; letter-spacing: .04em; }
.tile .value { margin-top: 3px; font-weight: 600; overflow-wrap: anywhere; }
.findings { display: grid; gap: 8px; margin: 0; padding: 0; list-style: none; }
.findings li { display: flex; gap: 10px; align-items: flex-start; padding: 10px 14px; border-radius: 8px; border-left: 4px solid; overflow-wrap: anywhere; }
.findings li.bad { background: var(--bad-bg); border-color: var(--bad); }
.findings li.info { background: var(--info-bg); border-color: var(--info); }
.mark { flex: none; width: 20px; height: 20px; margin-top: 1px; border-radius: 50%; display: grid; place-items: center;
  color: #fff; font-size: 12px; font-weight: 700; }
.bad .mark { background: var(--bad); }
.info .mark { background: var(--info); }
.muted { color: var(--muted); }
details { margin: 6px 0; border: 1px solid var(--border); border-radius: 8px; background: var(--surface); }
summary { display: flex; align-items: center; gap: 10px; padding: 9px 14px; cursor: pointer; list-style: none; }
summary::-webkit-details-marker { display: none; }
summary::before { content: "\25B8"; color: var(--muted); transition: transform .15s; }
details[open] summary::before { transform: rotate(90deg); }
summary .title { flex: 1; font-weight: 500; }
summary .hint { color: var(--muted); font-size: 12px; }
details.empty summary .title { color: var(--muted); font-weight: 400; }
summary:hover { background: var(--surface-2); border-radius: 8px; }
details[open] summary { border-bottom: 1px solid var(--border); border-radius: 8px 8px 0 0; }

/* Содержимое раздела: блоки друг под другом */
.section-body { display: grid; gap: 14px; padding: 14px 16px 16px; min-width: 0; }
.section-body > * { min-width: 0; }

/* Пояснения */
.lines { display: grid; gap: 2px; font-size: 14px; overflow-wrap: anywhere; }
.lines.muted { color: var(--muted); }
.lines.error { padding: 8px 12px; border-radius: 6px; background: var(--bad-bg); color: var(--bad); }

/* Подзаголовок внутри раздела: путь к логу, раздел политик */
.block-head { margin: 6px 0 -6px; color: var(--muted); font: 600 12.5px/1.4 var(--mono); overflow-wrap: anywhere; }
.block-head:first-child { margin-top: 0; }

/* Вывод утилит и конфиги */
pre.raw { margin: 0; padding: 10px 12px; overflow-x: auto; border-radius: 6px; background: var(--surface-2);
  font: 12.5px/1.5 var(--mono); white-space: pre; tab-size: 4; }

/* Пары «параметр: значение» */
.kv { display: grid; grid-template-columns: minmax(160px, max-content) minmax(0, 1fr); gap: 6px 24px; font-size: 14px; }
.kv .k { color: var(--muted); }
.kv .v { overflow-wrap: anywhere; font-variant-numeric: tabular-nums; }
.kv .kv-head { grid-column: 1 / -1; margin-top: 12px; padding-bottom: 4px; border-bottom: 1px solid var(--border); font-weight: 600; }
.kv .kv-head:first-child { margin-top: 0; }
.kv .kv-note { grid-column: 1 / -1; color: var(--muted); }

/* Таблицы */
.table-wrap { overflow-x: auto; border: 1px solid var(--border); border-radius: 6px; }
table { width: 100%; border-collapse: collapse; font-size: 13px; font-variant-numeric: tabular-nums; }
th { padding: 7px 12px; background: var(--surface-2); border-bottom: 1px solid var(--border);
  color: var(--muted); font-weight: 600; text-align: left; white-space: nowrap; }
td { padding: 6px 12px; border-bottom: 1px solid var(--border); vertical-align: top; overflow-wrap: break-word; }
tbody tr:last-child td { border-bottom: 0; }
tbody tr:nth-child(even) td { background: color-mix(in srgb, var(--surface-2) 45%, transparent); }
tbody tr:hover td { background: var(--surface-2); }

/* Метки статусов */
.pill { display: inline-block; padding: 0 8px; border-radius: 999px; font-size: 12px; font-weight: 600; line-height: 20px; white-space: nowrap; }
.pill.ok { background: var(--ok-bg); color: var(--ok); }
.pill.bad { background: var(--bad-bg); color: var(--bad); }
.pill.muted { background: var(--surface-2); color: var(--muted); }

@media (max-width: 640px) {
  .kv { grid-template-columns: minmax(0, 1fr); gap: 0; }
  .kv .k { margin-top: 8px; font-size: 12px; }
  .section-body { padding: 12px; }
}
@media print {
  nav { display: none; }
  body { background: #fff; }
  details { break-inside: avoid; }
  pre.raw { white-space: pre-wrap; }
  .table-wrap { overflow: visible; }
}
</style>
</head>
<body>
<div class="page">
{{BODY}}
</div>
<script>
(function () {
  function setOpen(open) { document.querySelectorAll('details').forEach(function (d) { d.open = open; }); }

  // Весь отчёт обычным текстом: удобно вставить в чат или письмо
  function asText() {
    var out = [document.querySelector('h1').textContent];
    document.querySelectorAll('header .meta, header .privacy').forEach(function (m) { out.push(m.textContent); });
    out.push('', '===== СВОДКА =====');
    document.querySelectorAll('.tile').forEach(function (t) {
      out.push(t.querySelector('.label').textContent + ': ' + t.querySelector('.value').textContent);
    });
    document.querySelectorAll('.findings li').forEach(function (li) {
      out.push('[' + li.querySelector('.mark').textContent + '] ' + li.querySelector('.text').textContent);
    });
    document.querySelectorAll('details').forEach(function (d) {
      out.push('', '===== ' + d.querySelector('.title').textContent + ' =====');
      d.querySelectorAll('.section-body > *').forEach(function (block) { out.push(blockAsText(block)); });
    });
    return out.join('\n');
  }

  function textsOf(elements) { return Array.prototype.map.call(elements, function (e) { return e.textContent; }); }

  // Один блок раздела текстом: таблица через « | », пары как «параметр: значение»
  function blockAsText(block) {
    if (block.matches('.table-wrap')) {
      return Array.prototype.map.call(block.querySelectorAll('tr'), function (tr) {
        return textsOf(tr.children).join(' | ');
      }).join('\n');
    }
    if (block.matches('.kv')) {
      var lines = [];
      Array.prototype.forEach.call(block.children, function (c) {
        if (c.classList.contains('k')) lines.push(c.textContent + ': ' + c.nextElementSibling.textContent);
        else if (c.classList.contains('kv-head')) lines.push('[' + c.textContent + ']');
        else if (c.classList.contains('kv-note')) lines.push(c.textContent);
      });
      return lines.join('\n');
    }
    if (block.matches('.block-head')) return '--- ' + block.textContent;
    if (block.matches('.lines')) return textsOf(block.children).join('\n');
    return block.textContent;
  }

  function copyFallback(text) {
    var area = document.createElement('textarea');
    area.value = text;
    area.style.position = 'fixed';
    area.style.opacity = '0';
    document.body.appendChild(area);
    area.select();
    document.execCommand('copy');
    area.remove();
  }

  function copyReport(button) {
    var text = asText();
    var done = function () {
      var label = button.textContent;
      button.textContent = 'Скопировано';
      setTimeout(function () { button.textContent = label; }, 1500);
    };
    if (navigator.clipboard && window.isSecureContext) {
      navigator.clipboard.writeText(text).then(done, function () { copyFallback(text); done(); });
    } else { copyFallback(text); done(); }
  }

  document.addEventListener('click', function (e) {
    var button = e.target.closest('button[data-action]');
    if (!button) return;
    var action = button.getAttribute('data-action');
    if (action === 'expand') setOpen(true);
    else if (action === 'collapse') setOpen(false);
    else if (action === 'copy') copyReport(button);
  });
  window.addEventListener('beforeprint', function () { setOpen(true); });
})();
</script>
</body>
</html>
'@

#endregion


#region ============ Запуск: сбор ============

if (-not $OutFile) {
    $OutFile = Join-Path ([Environment]::GetFolderPath('Desktop')) ('vpn-diag_{0:yyyy-MM-dd_HH-mm}.html' -f (Get-Date))
}

# Домены, которые не прячем в логах: наши проверочные сайты и проверяемый сервер
$KeepDomains = @($TestSites | ForEach-Object { ([uri]$_).Host }) + 'ipinfo.io'

Write-Host 'Диагностика VPN. Скрипт только читает систему и ничего не меняет.' -ForegroundColor Yellow
Write-Host 'Ссылки подписок, пароли, имя пользователя и компьютера в отчёте будут скрыты.'
Write-Host 'Подожди 1-3 минуты и не закрывай окно...' -ForegroundColor Yellow

$data = [ordered]@{}

Write-Host '  Права, процессы, порты'
$data.IsAdmin     = Test-IsAdmin
$data.Os          = Get-CimInstance Win32_OperatingSystem
$data.Clients     = Get-ClientProcessInfo
$data.Listening   = @(Get-ListeningPorts)
$data.ClientPorts = @(Select-ClientProxyPorts $data.Listening)

Write-Host '  Прокси'
$data.Proxy = Get-ProxySettings

Write-Host '  Адаптеры, Clash Verge'
$data.Adapters   = Get-VirtualAdapterInfo
$data.ClashVerge = Get-ClashVergeState

Write-Host '  DNS, hosts, время'
$data.Dns       = Get-DnsState
$data.ClockSkew = Get-ClockSkewSeconds

Write-Host '  Интернет и VPN насквозь'
$data.Direct   = Get-DirectConnectivity
$data.EndToEnd = @(Test-ClientProxyPorts $data.ClientPorts)

$data.ServerCheck = $null
if ($Server) {
    Write-Host "  Проверяю сервер $Server"
    $data.ServerCheck = Test-VpnServer $Server
    $KeepDomains += $data.ServerCheck.Host.ToLower()
}

Write-Host '  Защита, браузеры'
$data.Security   = Get-SecurityState
$data.Extensions = @(Get-BrowserExtensions)
$data.Browsers   = @(Get-InstalledBrowsers)

Write-Host '  Ищу файлы клиентов на диске'
$data.ClientExecutables = @(Find-ClientExecutables)

$findings = @(Get-Findings $data)

#endregion


#region ============ Запуск: отчёт ============

$sections = @(& {
    Set-ReportGroup 'Система'
    Invoke-Section 'Система' { $data.Os | Show-Properties Caption, Version, OSArchitecture, LastBootUpTime }
    Invoke-Section 'Запущено от админа' { [pscustomobject]@{ 'Администратор' = $data.IsAdmin } | Show-Properties }
    Invoke-Section 'Время' {
        $timeZone = Get-TimeZone
        $offsetSign = if ($timeZone.BaseUtcOffset -lt [TimeSpan]::Zero) { '-' } else { '+' }
        [pscustomobject]@{
            'Локальное время'                 = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
            'UTC'                             = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd HH:mm:ss')
            'Расхождение с реальным временем' = if ($null -ne $data.ClockSkew) { "$($data.ClockSkew) с" } else { 'сверить не удалось' }
            'Часовой пояс'                    = "$($timeZone.Id) (UTC$offsetSign$($timeZone.BaseUtcOffset.ToString('hh\:mm')))"
        } | Show-Properties
        Show-Heading 'Синхронизация времени (w32tm)'
        w32tm /query /status | Show-KeyValue
    }
    Invoke-Section 'Диск C' {
        Get-PSDrive C | Select-Object @{ Name = 'Свободно, ГБ'; Expression = { [math]::Round($_.Free / 1GB, 1) } },
                                      @{ Name = 'Всего, ГБ'; Expression = { [math]::Round(($_.Used + $_.Free) / 1GB, 1) } } |
            Show-Properties
    }
    Invoke-Section '.NET Desktop и WebView2' {
        $desktopRuntimes = @(Get-ChildItem "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App" -ErrorAction SilentlyContinue | ForEach-Object Name)
        $webView = (Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}' -ErrorAction SilentlyContinue).pv
        [pscustomobject]@{
            '.NET Desktop Runtime' = if ($desktopRuntimes.Count) { $desktopRuntimes -join ', ' } else { 'не установлен' }
            'WebView2'             = if ($webView) { $webView } else { 'не установлен' }
        } | Show-Properties
    }

    Set-ReportGroup 'VPN'
    Invoke-Section 'VPN насквозь (через порты запущенных клиентов)' {
        if ($data.EndToEnd.Count) { $data.EndToEnd | Select-Object Port, Process, Result } else { 'Нет слушающих портов VPN-клиентов' }
    }
    Invoke-Section 'Проверка сервера' {
        $check = $data.ServerCheck
        if ($check) {
            [pscustomobject]@{ 'Адрес' = $check.Address; 'TCP' = if ($check.TcpOk) { 'OK' } else { 'нет соединения' } } | Show-Properties
            Show-Heading 'TLS-рукопожатие (curl -v)'
            $check.TlsLines | Show-Raw
        }
        else { 'Пропущено: не задан параметр -Server' }
    }
    Invoke-Section 'Clash Verge: версия и служба' {
        $clash = $data.ClashVerge
        if ($clash.Installed) { [pscustomobject]@{ 'Clash Verge' = $clash.Version; 'Ядро' = $clash.Cores -join '; ' } | Show-Properties }
        else { 'Не установлен' }
        if ($clash.Services.Count) { $clash.Services | Select-Object Name, Status, StartType } else { 'Служба Clash Verge не установлена' }
    }
    Invoke-Section 'Clash Verge: настройки (без секретов)' {
        $data.ClashVerge.Settings | Where-Object { $_ -match $ClashVergeSettingsPattern -and $_ -notmatch '(?i)url|user|pass|token|secret|webdav' } | Show-Raw
    }
    Invoke-Section 'Clash Verge: базовый конфиг (только общие разделы)' {
        $configPath = "$ClashVergeDataDir\config.yaml"
        if (Test-Path $configPath) { Select-ClashConfigSafeLines $configPath | Select-Object -First 120 | Show-Raw } else { 'Нет файла' }
    }
    Invoke-Section 'Clash Verge: подписки (только имена)' {
        if ($data.ClashVerge.RemoteProfiles.Count) { $data.ClashVerge.RemoteProfiles | Select-Object Name, Current, Uid } else { 'Подписок нет' }
    }

    Set-ReportGroup 'Защита'
    Invoke-Section 'Антивирусы' {
        if ($data.Security.Antivirus.Count) { $data.Security.Antivirus | ForEach-Object { [pscustomobject]@{ 'Антивирус' = $_ } } }
        else { 'Не найдено' }
    }
    Invoke-Section 'Сторонний фаервол' {
        $firewalls = @(Get-CimInstance -Namespace root/SecurityCenter2 FirewallProduct -ErrorAction SilentlyContinue)
        if ($firewalls.Count) { $firewalls | Select-Object @{ Name = 'Фаервол'; Expression = { $_.displayName } } } else { 'Нет' }
    }
    Invoke-Section 'Фаервол: профили' { Get-NetFirewallProfile | Select-Object Name, Enabled, DefaultInboundAction, DefaultOutboundAction }
    Invoke-Section 'Фаервол: блок-правила на VPN-клиенты' {
        # Программы правил читаем одним запросом: по одному на правило в десятки раз медленнее
        $programByRule = @{}
        Get-NetFirewallApplicationFilter -All -ErrorAction SilentlyContinue | ForEach-Object { $programByRule[$_.InstanceID] = $_.Program }
        $rules = @(Get-NetFirewallRule -Action Block -Enabled True -ErrorAction SilentlyContinue | ForEach-Object {
            $program = $programByRule[$_.InstanceID]
            if ("$($_.DisplayName) $program" -match $ClientPattern) {
                [pscustomobject]@{ 'Правило' = $_.DisplayName; 'Направление' = "$($_.Direction)"; 'Программа' = $program }
            }
        })
        if ($rules.Count) { $rules } else { 'Нет' }
    }
    Invoke-Section 'Defender: статус' {
        $status = Get-MpComputerStatus
        $folderAccess = switch ((Get-MpPreference).EnableControlledFolderAccess) { 0 { 'выключен' } 1 { 'включён' } 2 { 'аудит' } default { "$_" } }
        [pscustomobject]@{
            'Режим работы'              = $status.AMRunningMode
            'Защита в реальном времени' = $status.RealTimeProtectionEnabled
            'Базы обновлены'            = $status.AntivirusSignatureLastUpdated
            'Controlled Folder Access'  = $folderAccess
        } | Show-Properties
    }
    Invoke-Section 'Defender: угрозы' {
        $threats = if ($Full) { $data.Security.Threats } else { $data.Security.ClientThreats }
        if ($threats.Count) { $threats | Select-Object InitialDetectionTime, Resources } else { 'Нет' }
        $hidden = $data.Security.Threats.Count - $threats.Count
        if ($hidden -gt 0) { "Других записей, не связанных с VPN-клиентами: $hidden (показываются с -Full)" }
    }
    Invoke-Section 'Defender: исключения' {
        $exclusions = @((Get-MpPreference).ExclusionPath | Where-Object { $_ })
        $shown = if ($Full) { $exclusions } else { @($exclusions | Where-Object { $_ -match $ClientPattern }) }
        if ($shown.Count) { $shown | Show-Raw } else { 'Нет исключений для VPN-клиентов' }
        $hidden = $exclusions.Count - $shown.Count
        if ($hidden -gt 0) { "Других исключений: $hidden (показываются с -Full)" }
    }

    Set-ReportGroup 'Прокси'
    Invoke-Section 'Прокси WinINet' { $data.Proxy.WinInet | Show-Properties ProxyEnable, ProxyServer, ProxyOverride, AutoConfigURL }
    Invoke-Section 'Прокси WinHTTP' { $data.Proxy.WinHttp | Show-Raw }
    Invoke-Section 'Прокси в переменных окружения' { if ($data.Proxy.Environment.Count) { $data.Proxy.Environment | Show-Raw } else { 'Нет' } }
    Invoke-Section 'Прокси и расширения через политики' {
        $PolicyKeys | Where-Object { Test-Path $_ } | ForEach-Object { Get-PolicyValues $_ -OnlyRelevant (-not $Full) }
    }
    Invoke-Section 'Расширения браузеров' {
        $extensions = if ($Full) { $data.Extensions } else { @($data.Extensions | Where-Object Proxy) }
        if ($extensions.Count) {
            $extensions | Sort-Object Browser, Name |
                Select-Object Browser, Name, Version, @{ Name = 'Прокси'; Expression = { if ($_.Proxy) { 'есть доступ' } else { '' } } }
        }
        else { 'Расширений с доступом к прокси нет' }
        if (-not $Full) { "Всего расширений: $($data.Extensions.Count) (полный список показывается с -Full)" }
    }

    Set-ReportGroup 'Сеть'
    Invoke-Section 'Подключение' {
        Get-NetAdapter -Physical | Select-Object Name, InterfaceDescription, Status, LinkSpeed, MediaType
        $wlan = @(Invoke-Netsh wlan show interfaces)
        if ($wlan -match 'privacy-location') { 'Подробности Wi-Fi недоступны: у терминала нет доступа к геолокации' }
        elseif ($Full) { $wlan | Show-KeyValue }
        else { $wlan | Where-Object { $_ -notmatch '(?i)SSID|Profile|Профиль|Physical address|Физический адрес|GUID' } | Show-KeyValue }
    }
    Invoke-Section 'Профиль сети' {
        # Name профиля сети у Wi-Fi совпадает с SSID
        $columns = @('InterfaceAlias', 'NetworkCategory', 'IPv4Connectivity', 'IPv6Connectivity')
        if ($Full) { $columns = @('Name') + $columns }
        Get-NetConnectionProfile | Select-Object $columns
    }
    Invoke-Section 'Адаптеры' { Get-NetAdapter -IncludeHidden | Select-Object Name, InterfaceDescription, Status }
    Invoke-Section 'Сетевые устройства' { Get-PnpDevice -Class Net | Select-Object Status, FriendlyName }
    Invoke-Section 'Фильтры на адаптерах (AV/VPN)' {
        Get-NetAdapterBinding | Where-Object { $_.Enabled -and $_.ComponentID -notmatch '^ms_' } | Select-Object Name, DisplayName, ComponentID
    }
    Invoke-Section 'Winsock-провайдеры' {
        Invoke-Netsh winsock show catalog | Where-Object { $_ -match '\.dll' } | ForEach-Object { $_.Trim() } | Sort-Object -Unique | Show-Raw
    }
    Invoke-Section 'VPN-профили Windows' {
        # Адрес сервера бывает корпоративным, его показываем только с -Full
        $columns = if ($Full) { 'Name', 'ServerAddress', 'ConnectionStatus' } else { 'Name', 'ConnectionStatus' }
        Get-VpnConnection -ErrorAction SilentlyContinue | Select-Object $columns
        Get-VpnConnection -AllUserConnection -ErrorAction SilentlyContinue | Select-Object $columns
    }
    Invoke-Section 'ipconfig' {
        if ($Full) { ipconfig /all | Show-KeyValue } else { Remove-IpconfigIdentifiers (ipconfig /all) | Show-KeyValue }
    }
    Invoke-Section 'Маршруты' { route print -4 | Show-Raw }
    Invoke-Section 'NRPT (DNS-правила)' {
        # Пространства имён NRPT обычно корпоративные домены, их показываем только с -Full
        if ($Full) { $data.Dns.Nrpt | Select-Object Namespace, NameServers }
        elseif ($data.Dns.Nrpt.Count) { "Правил: $($data.Dns.Nrpt.Count)"; $data.Dns.Nrpt | Select-Object NameServers }
        else { 'Нет' }
    }
    Invoke-Section 'DoH на адаптерах' {
        $doh = @(Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { (Split-Path $_.PSParentPath -Leaf) -match '^Doh6?$' } |
            ForEach-Object { [pscustomobject]@{ 'Сервер' = $_.PSChildName; 'DohFlags' = (Get-ItemProperty $_.PSPath).DohFlags } })
        if ($doh.Count) { $doh } else { 'Не настроен (обычный DNS)' }
    }
    Invoke-Section 'DNS google.com' { Resolve-DnsName google.com -DnsOnly | Select-Object Name, Type, IPAddress }
    Invoke-Section 'DNS: сравнение серверов (youtube.com)' {
        foreach ($dnsServer in @('системный') + $TestDnsServers) {
            $query = @{ Name = 'youtube.com'; Type = 'A'; DnsOnly = $true; ErrorAction = 'SilentlyContinue' }
            if ($dnsServer -ne 'системный') { $query.Server = $dnsServer }
            $answer = @(Resolve-DnsName @query | Where-Object IPAddress | ForEach-Object IPAddress) -join ', '
            [pscustomobject]@{ 'DNS-сервер' = $dnsServer; 'Ответ' = if ($answer) { $answer } else { 'нет ответа' } }
        }
    }
    Invoke-Section 'hosts' { if ($data.Dns.Hosts.Count) { $data.Dns.Hosts | Show-Raw } else { 'Пусто' } }
    Invoke-Section 'Ping по IP' { $TestDnsServers | ForEach-Object { ping -n 2 -w 1500 $_ } | Show-Raw }
    Invoke-Section 'HTTPS по IP (без DNS)' {
        foreach ($ip in '1.1.1.1', '8.8.8.8') { [pscustomobject]@{ 'Адрес' = "https://$ip"; 'Ответ (код, время)' = Test-Url "https://$ip" } }
    }
    Invoke-Section 'Проверка сайтов (как их видит система, через TUN если он включён)' {
        foreach ($url in $TestSites) { [pscustomobject]@{ 'Сайт' = $url; 'Ответ (код, время)' = Test-Url $url } }
    }
    Invoke-Section 'Внешний IP (напрямую, без прокси)' {
        [pscustomobject]@{ 'Внешний IP' = Format-IpInfo $data.Direct.ExternalIp -Detailed:$Full } | Show-Properties
    }
    Invoke-Section 'Слушающие порты' { $data.Listening | Select-Object LocalAddress, LocalPort, Process }

    Set-ReportGroup 'Установлено и запущено'
    Invoke-Section 'Процессы VPN-клиентов' { $data.Clients.Processes | Select-Object Name, Id, Path }
    Invoke-Section 'Службы' {
        Get-CimInstance Win32_Service | Where-Object { "$($_.Name) $($_.DisplayName) $($_.PathName)" -match $NetworkPattern } |
            Select-Object Name, State, StartMode, PathName
    }
    Invoke-Section 'Драйверы' {
        Get-CimInstance Win32_SystemDriver | Where-Object { "$($_.Name) $($_.DisplayName)" -match $NetworkPattern } |
            Select-Object Name, State, PathName
    }
    Invoke-Section 'Автозагрузка' {
        $startup = @(Get-CimInstance Win32_StartupCommand)
        $shown = if ($Full) { $startup } else { @($startup | Where-Object { "$($_.Name) $($_.Command)" -match $NetworkPattern }) }
        if ($shown.Count) { $shown | Select-Object Name, Command } else { 'Ничего, связанного с VPN и прокси' }
        if (-not $Full) { "Всего в автозагрузке: $($startup.Count) (полный список показывается с -Full)" }
    }
    Invoke-Section 'Планировщик (задачи не от Microsoft)' {
        $tasks = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.TaskPath -notlike '\Microsoft\*' } | ForEach-Object {
            [pscustomobject]@{
                Task  = "$($_.TaskPath)$($_.TaskName)"
                State = "$($_.State)"
                Run   = ($_.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -join '; '
            }
        })
        $shown = if ($Full) { $tasks } else { @($tasks | Where-Object { "$($_.Task) $($_.Run)" -match $NetworkPattern }) }
        if ($shown.Count) { $shown } else { 'Задач, связанных с VPN и прокси, нет' }
        if (-not $Full) { "Всего задач не от Microsoft: $($tasks.Count) (полный список показывается с -Full)" }
    }
    Invoke-Section 'Программы' {
        $programs = @(Get-ItemProperty $UninstallKeys -ErrorAction SilentlyContinue | Where-Object DisplayName | Sort-Object DisplayName -Unique)
        $shown = if ($Full) { $programs } else { @($programs | Where-Object DisplayName -match $InterferingSoftwarePattern) }
        if (-not $Full) { 'Только VPN, прокси, антивирусы, фильтры трафика и виртуализация.' }
        $shown | Select-Object DisplayName, DisplayVersion
        if (-not $Full) { "Всего установлено программ: $($programs.Count) (полный список показывается с -Full)" }
    }
    Invoke-Section 'Установленные браузеры' {
        if ($data.Browsers.Count) {
            $data.Browsers | Sort-Object Name | Select-Object Name, Version, @{ Name = 'Отметка'; Expression = { $_.Warning } }, Source, Path
        }
        else { 'Не найдено' }
    }

    Set-ReportGroup 'Файлы, логи, падения'
    Invoke-Section 'Где лежат клиенты' { $data.ClientExecutables | Select-Object FullName, LastWriteTime }
    Invoke-Section 'Логи клиентов' {
        $dirs = @(@($data.ClientExecutables | ForEach-Object DirectoryName) +
            @(Get-ChildItem $env:APPDATA, $env:LOCALAPPDATA -Directory -ErrorAction SilentlyContinue |
                Where-Object Name -match $ClientDataDirPattern | ForEach-Object FullName) |
            Where-Object { $_ } | Sort-Object -Unique)
        if (-not $Full) { 'Домены, внешние IP и UUID в строках логов заменены на <домен>, <ip>, <uuid>.' }
        if ($dirs.Count) {
            Get-ChildItem $dirs -Recurse -Depth 3 -File -Include *.log, *.txt -ErrorAction SilentlyContinue |
                Where-Object { $_.DirectoryName -match 'log' } |
                Sort-Object LastWriteTime -Descending | Select-Object -First 4 |
                ForEach-Object {
                    Show-Heading "$($_.FullName)  ·  $($_.LastWriteTime.ToString('yyyy-MM-dd HH:mm'))"
                    Get-LogSummary $_.FullName
                }
        }
    }
    Invoke-Section 'Падения приложений (14 дней)' {
        Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Id = 1000, 1026; StartTime = (Get-Date).AddDays(-14) } -ErrorAction SilentlyContinue |
            Where-Object Message -match $ClientPattern | Select-Object -First 15 |
            ForEach-Object {
                Show-Heading "$($_.TimeCreated.ToString('yyyy-MM-dd HH:mm'))  ·  событие $($_.Id)"
                Limit-Text $_.Message 600 | Show-Raw
            }
    }
})

# Маскируем всё, что попадёт в файл, до превращения в HTML: регулярки рассчитаны на обычный текст
foreach ($section in $sections) { foreach ($block in $section.Blocks) { Protect-ReportBlock $block } }
$tiles = @(Get-SummaryTiles $data | ForEach-Object { $_.Value = Protect-Report $_.Value; $_ })
$findings = @($findings | ForEach-Object { Protect-Report $_ })

$meta = @(
    "Создан $(Get-Date -Format 'yyyy-MM-dd HH:mm'), версия скрипта $ScriptVersion"
    $(if ($Full) { 'Режим: расширенный (-Full), полные списки включены' }
      else { 'Режим: обычный. Полные списки программ, расширений, задач и т. п. не собирались, домены в логах скрыты' })
)
$privacy = 'Всегда скрыты: ссылки подписок, ключи, пароли, токены, имя пользователя и компьютера, MAC-адреса и BSSID.'

$html = New-HtmlReport -Title 'Отчёт VPN-диагностики' -Meta $meta -Privacy $privacy -Tiles $tiles -Findings $findings -Sections $sections
# UTF-8 с BOM: так файл одинаково читается и в Windows PowerShell 5.1, и в PowerShell 7, и в браузере
[IO.File]::WriteAllText($OutFile, $html, (New-Object Text.UTF8Encoding $true))

Write-Host "Готово! Файл: $OutFile" -ForegroundColor Green
Write-Host 'Перед отправкой можно открыть его и посмотреть, что в нём. Пришли его мне.' -ForegroundColor Green
if (-not $NoOpen) { explorer.exe /select,$OutFile }

#endregion
