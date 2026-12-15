#Requires -Version 7.0

<#
.SYNOPSIS
    Помощник однократного ручного обновления v2Flux на Windows.

.DESCRIPTION
    Обновляет установленную копию v2Flux из релизного ZIP, не перезаписывая
    пользовательские данные и существующие файлы в bin\. Скрипт рассчитан на
    переход со старых версий (8.0.5.1–8.0.5.5), где встроенный апдейтер
    сломан. В 8.0.5.6 он уже исправлен, для 8.0.5.7 и новее используйте
    встроенное обновление.

    Порядок работы:
      1. Проверяет ZIP, SHA-256 (по -ExpectedSha256 и/или SHA256SUMS.txt),
         папку установки и отсутствие запущенного v2rayN.
      2. Распаковывает ZIP в новый staging и проверяет, что внутри ровно одна
         верхнеуровневая папка.
      3. Строит полный список файлов к копированию до изменения установки.
      4. Сохраняет guiConfigs, binConfigs, guiNConfig.json, guiNDB.db и
         README-WINDOWS.txt в отдельную резервную копию.
      5. Делает временную копию перезаписываемых файлов установки и копирует
         новые файлы. При ошибке откатывает уже сделанные изменения.
      6. Не запускает приложение. Печатает путь backup и инструкцию проверки
         версии.

    Скрипт не скачивает файлы и не использует внешние модули. Приложение
    должно быть закрыто. Существующие файлы в bin\ (пользовательские ядра)
    не заменяются, как это делает AmazTool.

.PARAMETER ZipPath
    Путь к релизному ZIP. Обязателен.

.PARAMETER InstallPath
    Существующая папка установки, в которой есть v2rayN.exe. Обязателен.

.PARAMETER SumsPath
    Необязательный путь к SHA256SUMS.txt. Для имени ZIP берётся только
    последний сегмент пути, например v2FlashL-windows-64-desktop.zip.

.PARAMETER ExpectedSha256
    Необязательный ожидаемый SHA-256 ZIP. Регистр не важен. Если заданы и
    -ExpectedSha256, и -SumsPath, проверяются оба значения.

.PARAMETER StagePath
    Необязательная папка распаковки. По умолчанию:
    $env:TEMP\v2flashl-manual-update.

.PARAMETER BackupPath
    Необязательный путь резервной копии. По умолчанию рядом с установкой:
    v2flashl-backup-<yyyyMMdd-HHmmss>.

.PARAMETER KeepBackup
    Оставить резервную копию. Она сохраняется по умолчанию в любом случае,
    ключ оставлен для явности.

.PARAMETER ForceClose
    Явно разрешить закрыть процессы v2rayN, относящиеся к этой установке.
    Без ключа скрипт останавливается и просит закрыть приложение вручную.

.PARAMETER Force
    Пересоздать staging, если он уже существует и был создан этим скриптом.
    Чужой staging не удаляется.

.PARAMETER WhatIf
    Показать план и ничего не менять. Синоним -DryRun.

.PARAMETER DryRun
    Показать план и ничего не менять. Синоним -WhatIf.

.EXAMPLE
    pwsh -NoProfile -File .\manual-update.ps1 `
        -ZipPath "$env:USERPROFILE\Downloads\v2FlashL-windows-64-desktop.zip" `
        -InstallPath "C:\Apps\v2FlashL" `
        -SumsPath "$env:USERPROFILE\Downloads\SHA256SUMS.txt"

.EXAMPLE
    pwsh -NoProfile -File .\manual-update.ps1 `
        -ZipPath "$env:USERPROFILE\Downloads\v2FlashL-windows-64-desktop.zip" `
        -InstallPath "C:\Apps\v2FlashL" `
        -ExpectedSha256 "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" `
        -WhatIf
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ZipPath,

    [Parameter(Mandatory = $true)]
    [string]$InstallPath,

    [string]$SumsPath = '',

    [string]$ExpectedSha256 = '',

    [string]$StagePath = '',

    [string]$BackupPath = '',

    [switch]$KeepBackup,

    [switch]$ForceClose,

    [switch]$Force,

    [switch]$WhatIf,

    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$script:LauncherName = 'v2rayN.exe'
$script:ProcessName = 'v2rayN'
$script:StageMarkerSuffix = '.manual-update-owner'
$script:DataItems = @(
    'guiConfigs'
    'binConfigs'
    'guiNConfig.json'
    'guiNDB.db'
    'README-WINDOWS.txt'
)
$script:ProtectedRoots = @(
    'guiConfigs'
    'binConfigs'
    'guiTemps'
    'guiBackups'
)
$script:ProtectedFiles = @(
    'guiNConfig.json'
    'guiNDB.db'
)


#region Общие утилиты

function Get-TimestampText {
    <#
    .SYNOPSIS
        Возвращает время в стабильном формате независимо от культуры системы.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Format
    )

    return (Get-Date).ToString($Format, [System.Globalization.CultureInfo]::InvariantCulture)
}

#endregion


#region Пути и проверки путей

function Get-NormalizedPath {
    <#
    .SYNOPSIS
        Приводит путь к абсолютному виду без завершающего разделителя.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    $root = [System.IO.Path]::GetPathRoot($fullPath)
    if ($fullPath.Length -gt $root.Length) {
        $trimChars = [char[]]@(
            [System.IO.Path]::DirectorySeparatorChar
            [System.IO.Path]::AltDirectorySeparatorChar
        )
        $fullPath = $fullPath.TrimEnd($trimChars)
    }
    return $fullPath
}

function Test-IsRootPath {
    <#
    .SYNOPSIS
        Проверяет, является ли путь корнем диска или UNC-ресурса.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    $normalized = Get-NormalizedPath -Path $Path
    $root = [System.IO.Path]::GetPathRoot($normalized)
    $trimChars = [char[]]@(
        [System.IO.Path]::DirectorySeparatorChar
        [System.IO.Path]::AltDirectorySeparatorChar
    )
    $normalizedTrimmed = $normalized.TrimEnd($trimChars)
    $rootTrimmed = $root.TrimEnd($trimChars)
    return [string]::Equals(
        $normalizedTrimmed,
        $rootTrimmed,
        [System.StringComparison]::OrdinalIgnoreCase
    )
}

function Test-PathEqual {
    <#
    .SYNOPSIS
        Сравнивает два пути без учёта регистра.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [string]$OtherPath
    )

    $left = Get-NormalizedPath -Path $Path
    $right = Get-NormalizedPath -Path $OtherPath
    return [string]::Equals($left, $right, [System.StringComparison]::OrdinalIgnoreCase)
}

function Test-PathUnderDirectory {
    <#
    .SYNOPSIS
        Проверяет, что путь является строгим потомком указанной папки.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$BasePath,
        [Parameter(Mandatory = $true)]
        [string]$CandidatePath
    )

    $base = Get-NormalizedPath -Path $BasePath
    $candidate = Get-NormalizedPath -Path $CandidatePath
    $comparison = [System.StringComparison]::OrdinalIgnoreCase
    if ([string]::Equals($base, $candidate, $comparison)) {
        return $false
    }
    $trimChars = [char[]]@(
        [System.IO.Path]::DirectorySeparatorChar
        [System.IO.Path]::AltDirectorySeparatorChar
    )
    $prefix = $base.TrimEnd($trimChars) + [System.IO.Path]::DirectorySeparatorChar
    return $candidate.StartsWith($prefix, $comparison)
}

function Confirm-SeparatePath {
    <#
    .SYNOPSIS
        Не даёт staging или backup пересечься с папкой установки.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot
    )

    if (Test-IsRootPath -Path $Path) {
        throw ("{0} не может быть корнем диска: {1}" -f $Name, $Path)
    }
    if (Test-PathEqual -Path $Path -OtherPath $InstallRoot) {
        throw ("{0} совпадает с папкой установки: {1}" -f $Name, $Path)
    }
    if (Test-PathUnderDirectory -BasePath $InstallRoot -CandidatePath $Path) {
        throw ("{0} не должен находиться внутри папки установки: {1}" -f $Name, $Path)
    }
    if (Test-PathUnderDirectory -BasePath $Path -CandidatePath $InstallRoot) {
        throw ("{0} не должен содержать папку установки: {1}" -f $Name, $Path)
    }
}

function Confirm-PathsDoNotOverlap {
    <#
    .SYNOPSIS
        Не даёт staging и backup вложиться друг в друга или совпасть.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$FirstName,
        [Parameter(Mandatory = $true)]
        [string]$FirstPath,
        [Parameter(Mandatory = $true)]
        [string]$SecondName,
        [Parameter(Mandatory = $true)]
        [string]$SecondPath
    )

    if (Test-PathEqual -Path $FirstPath -OtherPath $SecondPath) {
        throw ("{0} и {1} совпадают: {2}" -f $FirstName, $SecondName, $FirstPath)
    }
    if (Test-PathUnderDirectory -BasePath $FirstPath -CandidatePath $SecondPath) {
        throw ("{0} не должен находиться внутри {1}: {2}" -f $SecondName, $FirstName, $SecondPath)
    }
    if (Test-PathUnderDirectory -BasePath $SecondPath -CandidatePath $FirstPath) {
        throw ("{0} не должен находиться внутри {1}: {2}" -f $FirstName, $SecondName, $FirstPath)
    }
}

#endregion


#region ZIP, staging и план копирования

function Get-ZipFileList {
    <#
    .SYNOPSIS
        Читает ZIP без распаковки и возвращает пути файлов относительно
        единственной верхнеуровневой папки.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not ('System.IO.Compression.ZipArchive' -as [type])) {
        Add-Type -AssemblyName System.IO.Compression
    }

    $stream = $null
    $archive = $null
    try {
        $stream = [System.IO.File]::OpenRead($Path)
        $archive = [System.IO.Compression.ZipArchive]::new(
            $stream,
            [System.IO.Compression.ZipArchiveMode]::Read,
            $false
        )
    } catch {
        if ($null -ne $stream) {
            $stream.Dispose()
        }
        throw ("Не удалось открыть ZIP {0}: {1}" -f $Path, $_.Exception.Message)
    }

    try {
        $relativePaths = [System.Collections.Generic.List[string]]::new()
        $roots = [System.Collections.Generic.HashSet[string]]::new(
            [System.StringComparer]::OrdinalIgnoreCase
        )
        $seen = [System.Collections.Generic.HashSet[string]]::new(
            [System.StringComparer]::OrdinalIgnoreCase
        )

        foreach ($entry in $archive.Entries) {
            $fullName = $entry.FullName
            if ([string]::IsNullOrWhiteSpace($fullName)) {
                continue
            }

            $isDirectory = $fullName.EndsWith('/')
            $trimmed = $fullName.TrimEnd('/')
            if ($trimmed.Length -eq 0) {
                continue
            }
            if ($trimmed.Contains('\')) {
                throw ("ZIP содержит обратный слэш в пути: {0}" -f $fullName)
            }
            if ($trimmed.Contains(':')) {
                throw ("ZIP содержит двоеточие в пути: {0}" -f $fullName)
            }
            if ($trimmed.StartsWith('/') -or $trimmed -match '^[A-Za-z]:') {
                throw ("ZIP содержит абсолютный путь: {0}" -f $fullName)
            }

            $segments = @($trimmed -split '/')
            foreach ($segment in $segments) {
                if ($segment.Length -eq 0 -or $segment -eq '.' -or $segment -eq '..') {
                    throw ("ZIP содержит недопустимый путь: {0}" -f $fullName)
                }
            }

            $null = $roots.Add($segments[0])
            if ($isDirectory) {
                continue
            }
            if ($segments.Count -lt 2) {
                throw ("ZIP содержит файл в корне, а ожидается одна верхнеуровневая папка: {0}" -f $fullName)
            }

            $relative = ($segments[1..($segments.Count - 1)] -join '/')
            if (-not $seen.Add($relative)) {
                throw ("ZIP содержит повторяющийся путь: {0}" -f $relative)
            }
            $relativePaths.Add($relative)
        }

        if ($relativePaths.Count -eq 0) {
            throw 'ZIP не содержит файлов.'
        }
        if ($roots.Count -ne 1) {
            throw ("ZIP должен содержать ровно одну верхнеуровневую папку, найдено: {0}." -f $roots.Count)
        }

        $rootName = @($roots)[0]
        $launcherFound = $false
        foreach ($relative in $relativePaths) {
            if ([string]::Equals($relative, $script:LauncherName, [System.StringComparison]::OrdinalIgnoreCase)) {
                $launcherFound = $true
                break
            }
        }
        if (-not $launcherFound) {
            throw ("В ZIP нет {0} в верхнеуровневой папке {1}." -f $script:LauncherName, $rootName)
        }

        return @($relativePaths | Sort-Object)
    } catch [System.IO.InvalidDataException] {
        throw ("Не удалось прочитать ZIP {0}: {1}" -f $Path, $_.Exception.Message)
    } finally {
        $archive.Dispose()
        $stream.Dispose()
    }
}

function Get-ReleaseRoot {
    <#
    .SYNOPSIS
        Проверяет, что в staging ровно одна папка и в ней есть v2rayN.exe.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$StageRoot
    )

    $topItems = @(Get-ChildItem -LiteralPath $StageRoot -Force)
    if ($topItems.Count -ne 1) {
        throw ("В staging должна быть ровно одна верхнеуровневая папка, найдено элементов: {0}." -f $topItems.Count)
    }

    $releaseRoot = $topItems[0]
    if (-not $releaseRoot.PSIsContainer) {
        throw ("Верхнеуровневый элемент ZIP не является папкой: {0}." -f $releaseRoot.Name)
    }

    $launcherPath = Join-Path -Path $releaseRoot.FullName -ChildPath $script:LauncherName
    if (-not (Test-Path -LiteralPath $launcherPath -PathType Leaf)) {
        throw ("В распакованной папке нет {0}: {1}" -f $script:LauncherName, $releaseRoot.FullName)
    }

    return $releaseRoot.FullName
}

function Test-ReleaseContents {
    <#
    .SYNOPSIS
        Сверяет распакованные файлы со списком файлов из ZIP.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$ReleaseRoot,
        [Parameter(Mandatory = $true)]
        [string[]]$ExpectedRelativePaths
    )

    $actual = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase
    )
    $files = @(Get-ChildItem -LiteralPath $ReleaseRoot -File -Recurse -Force)
    foreach ($file in $files) {
        $relative = [System.IO.Path]::GetRelativePath($ReleaseRoot, $file.FullName)
        $normalized = $relative.Replace('\', '/')
        $null = $actual.Add($normalized)
    }

    $expected = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase
    )
    foreach ($relative in $ExpectedRelativePaths) {
        $null = $expected.Add($relative)
    }

    if ($actual.Count -ne $expected.Count) {
        throw ("Staging не совпадает с ZIP по числу файлов: в ZIP {0}, распаковано {1}." -f $expected.Count, $actual.Count)
    }
    foreach ($relative in $expected) {
        if (-not $actual.Contains($relative)) {
            throw ("После распаковки не найден файл: {0}" -f $relative)
        }
    }
}

function Test-ProtectedRelativePath {
    <#
    .SYNOPSIS
        Определяет пользовательские данные, которые нельзя перезаписывать.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$RelativePath
    )

    $normalized = $RelativePath.Replace('\', '/')
    $firstSegment = ($normalized -split '/', 2)[0]
    foreach ($root in $script:ProtectedRoots) {
        if ([string]::Equals($firstSegment, $root, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    foreach ($file in $script:ProtectedFiles) {
        if ([string]::Equals($normalized, $file, [System.StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

function Assert-NoFileAncestor {
    <#
    .SYNOPSIS
        Проверяет, что на пути к целевому файлу нет файла вместо папки.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Root,
        [Parameter(Mandatory = $true)]
        [string]$RelativePath
    )

    $segments = @($RelativePath -split '/')
    if ($segments.Count -le 1) {
        return
    }

    $parentSegments = @($segments[0..($segments.Count - 2)])
    $current = $Root
    foreach ($segment in $parentSegments) {
        $current = Join-Path -Path $current -ChildPath $segment
        if (Test-Path -LiteralPath $current -PathType Leaf) {
            throw ("На пути к файлу уже существует файл вместо папки: {0}" -f $current)
        }
    }
}

function New-UpdatePlan {
    <#
    .SYNOPSIS
        Строит список файлов к копированию и проверяет конфликты до изменений.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot,
        [Parameter(Mandatory = $true)]
        [string[]]$RelativePaths,
        [string]$SourceRoot = ''
    )

    $copyItems = [System.Collections.Generic.List[object]]::new()
    $keptItems = [System.Collections.Generic.List[string]]::new()
    $protectedItems = [System.Collections.Generic.List[string]]::new()
    $seenDestinations = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::OrdinalIgnoreCase
    )

    foreach ($relativePath in $RelativePaths) {
        $normalized = $relativePath.Replace('\', '/')
        if ([string]::IsNullOrWhiteSpace($normalized)) {
            continue
        }
        if ($normalized.StartsWith('/') -or $normalized -match '^[A-Za-z]:') {
            throw ("Недопустимый относительный путь: {0}" -f $relativePath)
        }
        if ($normalized.Contains(':')) {
            throw ("Недопустимый относительный путь: {0}" -f $relativePath)
        }

        $segments = @($normalized -split '/')
        foreach ($segment in $segments) {
            if ($segment.Length -eq 0 -or $segment -eq '.' -or $segment -eq '..') {
                throw ("Недопустимый относительный путь: {0}" -f $relativePath)
            }
        }

        if (Test-ProtectedRelativePath -RelativePath $normalized) {
            $protectedItems.Add($normalized)
            continue
        }

        $fileSystemRelative = $normalized.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        $destination = Join-Path -Path $InstallRoot -ChildPath $fileSystemRelative
        $destination = Get-NormalizedPath -Path $destination
        if (-not (Test-PathUnderDirectory -BasePath $InstallRoot -CandidatePath $destination)) {
            throw ("Путь выходит за пределы папки установки: {0}" -f $normalized)
        }
        if (-not $seenDestinations.Add($destination)) {
            throw ("Два файла ZIP ведут в один путь: {0}" -f $normalized)
        }

        $exists = Test-Path -LiteralPath $destination
        if ($exists -and (Test-Path -LiteralPath $destination -PathType Container)) {
            throw ("Нельзя заменить папку файлом: {0}" -f $destination)
        }
        Assert-NoFileAncestor -Root $InstallRoot -RelativePath $normalized

        $isUnderBin = $normalized.StartsWith('bin/', [System.StringComparison]::OrdinalIgnoreCase)
        if ($isUnderBin -and $exists) {
            $keptItems.Add($normalized)
            continue
        }

        $sourcePath = ''
        if (-not [string]::IsNullOrWhiteSpace($SourceRoot)) {
            $sourcePath = Join-Path -Path $SourceRoot -ChildPath $fileSystemRelative
            if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
                throw ("Не найден исходный файл: {0}" -f $sourcePath)
            }
        }

        $copyItems.Add([pscustomobject]@{
            RelativePath = $normalized
            SourcePath = $sourcePath
            DestinationPath = $destination
            Exists = [bool]$exists
        })
    }

    if ($copyItems.Count -eq 0) {
        throw 'После проверок нечего копировать: ZIP не похож на релиз v2Flux.'
    }

    return [pscustomobject]@{
        CopyItems = @($copyItems)
        KeptItems = @($keptItems)
        ProtectedItems = @($protectedItems)
    }
}

function Show-UpdatePlan {
    <#
    .SYNOPSIS
        Печатает план: пути, режим, список копируемых и сохраняемых файлов.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [object]$Plan,
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot,
        [Parameter(Mandatory = $true)]
        [string]$StageRoot,
        [Parameter(Mandatory = $true)]
        [string]$BackupRoot,
        [Parameter(Mandatory = $true)]
        [string]$ZipPath,
        [Parameter(Mandatory = $true)]
        [string]$ActualHash,
        [switch]$IsDryRun
    )

    $copyItems = @($Plan.CopyItems)
    $keptItems = @($Plan.KeptItems)
    $protectedItems = @($Plan.ProtectedItems)
    $overwriteCount = @($copyItems | Where-Object { $_.Exists }).Count
    $newCount = $copyItems.Count - $overwriteCount

    Write-Host ''
    Write-Host 'План обновления' -ForegroundColor Cyan
    Write-Host ("  ZIP:        {0}" -f $ZipPath)
    Write-Host ("  SHA-256:    {0}" -f $ActualHash)
    Write-Host ("  Установка:  {0}" -f $InstallRoot)
    Write-Host ("  Staging:    {0}" -f $StageRoot)
    Write-Host ("  Backup:     {0}" -f $BackupRoot)
    if ($IsDryRun) {
        Write-Host '  Режим:      -WhatIf/-DryRun, изменения не вносятся' -ForegroundColor Yellow
    }
    Write-Host ("  Файлов к копированию: {0} (замена: {1}, новых: {2})" -f $copyItems.Count, $overwriteCount, $newCount)
    if ($protectedItems.Count -gt 0) {
        Write-Host ("  Защищённые данные в ZIP (пропуск): {0}" -f ($protectedItems -join ', ')) -ForegroundColor Yellow
    }
    if ($keptItems.Count -gt 0) {
        Write-Host ("  Существующие файлы bin\ (сохранить): {0}" -f $keptItems.Count) -ForegroundColor Yellow
    }

    Write-Host ''
    Write-Host 'Файлы к копированию:' -ForegroundColor Cyan
    foreach ($item in $copyItems) {
        if ($item.Exists) {
            Write-Host ("  ~ {0}" -f $item.RelativePath)
        } else {
            Write-Host ("  + {0}" -f $item.RelativePath)
        }
    }

    if ($keptItems.Count -gt 0) {
        Write-Host ''
        Write-Host 'Существующие файлы bin\ останутся без изменений:' -ForegroundColor Cyan
        foreach ($relativePath in $keptItems) {
            Write-Host ("  = {0}" -f $relativePath)
        }
    }

    Write-Host ''
    Write-Host 'Обозначения: + новый файл, ~ замена существующего, = оставлен существующий.' -ForegroundColor DarkGray
    Write-Host ''
}

#endregion


#region Проверка запущенного приложения

function Get-V2rayNProcessInfo {
    <#
    .SYNOPSIS
        Возвращает PID и, если доступен, путь процессов v2rayN.
    #>
    $result = [System.Collections.Generic.List[object]]::new()
    $processes = @(Get-Process -Name $script:ProcessName -ErrorAction SilentlyContinue)
    foreach ($process in $processes) {
        $path = ''
        try {
            $path = [string]$process.Path
        } catch {
            $path = ''
        }
        $result.Add([pscustomobject]@{
            Id = $process.Id
            Path = $path
        })
    }
    return @($result)
}

function Get-ProcessDisplayPath {
    <#
    .SYNOPSIS
        Возвращает путь процесса или понятную заглушку.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [object]$ProcessInfo
    )

    if ([string]::IsNullOrWhiteSpace($ProcessInfo.Path)) {
        return 'путь недоступен'
    }
    return $ProcessInfo.Path
}

function Assert-AppNotRunning {
    <#
    .SYNOPSIS
        Требует закрыть v2rayN. С -ForceClose закрывает только процессы
        этой установки, чужие процессы не трогает.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot,
        [switch]$ForceClose,
        [switch]$IsDryRun
    )

    $processes = @(Get-V2rayNProcessInfo)
    if ($processes.Count -eq 0) {
        return
    }

    $installProcesses = [System.Collections.Generic.List[object]]::new()
    $foreignProcesses = [System.Collections.Generic.List[object]]::new()
    $unknownProcesses = [System.Collections.Generic.List[object]]::new()
    foreach ($processInfo in $processes) {
        if ([string]::IsNullOrWhiteSpace($processInfo.Path)) {
            $unknownProcesses.Add($processInfo)
            continue
        }
        if (Test-PathUnderDirectory -BasePath $InstallRoot -CandidatePath $processInfo.Path) {
            $installProcesses.Add($processInfo)
        } else {
            $foreignProcesses.Add($processInfo)
        }
    }

    if ($IsDryRun) {
        Write-Warning 'v2rayN запущен. План будет построен, но реальный запуск потребует закрыть приложение.'
        if ($ForceClose) {
            Write-Warning 'В режиме -WhatIf/-DryRun процессы не закрываются, даже с -ForceClose.'
        }
        foreach ($processInfo in $processes) {
            Write-Warning ("  PID {0}: {1}" -f $processInfo.Id, (Get-ProcessDisplayPath -ProcessInfo $processInfo))
        }
        return
    }

    if (-not $ForceClose) {
        $details = [System.Collections.Generic.List[string]]::new()
        foreach ($processInfo in $processes) {
            $details.Add(("PID {0}: {1}" -f $processInfo.Id, (Get-ProcessDisplayPath -ProcessInfo $processInfo)))
        }
        throw ("v2rayN запущен. Закройте приложение через трей → «Выход» и повторите запуск.`n" + ($details -join "`n"))
    }

    foreach ($processInfo in $installProcesses) {
        try {
            Stop-Process -Id $processInfo.Id -Force -ErrorAction Stop
            Wait-Process -Id $processInfo.Id -Timeout 5 -ErrorAction SilentlyContinue
            Write-Host ("  Закрыт процесс PID {0}." -f $processInfo.Id)
        } catch {
            Write-Warning ("Не удалось закрыть PID {0}: {1}" -f $processInfo.Id, $_.Exception.Message)
        }
    }
    foreach ($processInfo in $foreignProcesses) {
        Write-Warning ("Процесс PID {0} относится к другому каталогу и не закрывается: {1}" -f $processInfo.Id, (Get-ProcessDisplayPath -ProcessInfo $processInfo))
    }
    foreach ($processInfo in $unknownProcesses) {
        Write-Warning ("У процесса PID {0} не удалось определить путь, автоматически не закрываю." -f $processInfo.Id)
    }

    $remaining = [System.Collections.Generic.List[object]]::new()
    foreach ($processInfo in @(Get-V2rayNProcessInfo)) {
        $sameInstall = $false
        if ([string]::IsNullOrWhiteSpace($processInfo.Path)) {
            $sameInstall = $true
        } else {
            $sameInstall = Test-PathUnderDirectory -BasePath $InstallRoot -CandidatePath $processInfo.Path
        }
        if ($sameInstall) {
            $remaining.Add($processInfo)
        }
    }

    if ($remaining.Count -gt 0) {
        $details = [System.Collections.Generic.List[string]]::new()
        foreach ($processInfo in $remaining) {
            $details.Add(("PID {0}: {1}" -f $processInfo.Id, (Get-ProcessDisplayPath -ProcessInfo $processInfo)))
        }
        throw ("Не удалось закрыть v2rayN. Закройте приложение вручную и повторите.`n" + ($details -join "`n"))
    }
}

#endregion


#region Резервные копии

function Get-ExistingUserDataItems {
    <#
    .SYNOPSIS
        Возвращает существующие элементы данных из фиксированного списка.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot
    )

    $items = [System.Collections.Generic.List[string]]::new()
    foreach ($item in $script:DataItems) {
        $path = Join-Path -Path $InstallRoot -ChildPath $item
        if (Test-Path -LiteralPath $path) {
            $items.Add($item)
        }
    }
    return @($items)
}

function Copy-UserDataBackup {
    <#
    .SYNOPSIS
        Копирует пользовательские данные и критичные файлы в отдельный backup.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot,
        [Parameter(Mandatory = $true)]
        [string]$BackupRoot,
        [Parameter(Mandatory = $true)]
        [string]$ZipPath,
        [Parameter(Mandatory = $true)]
        [string]$ActualHash,
        [string[]]$ExistingItems = @()
    )

    try {
        New-Item -ItemType Directory -Path $BackupRoot -Force -ErrorAction Stop | Out-Null
    } catch {
        throw ("Не удалось создать папку backup {0}: {1}. Установка не изменялась." -f $BackupRoot, $_.Exception.Message)
    }

    foreach ($item in $ExistingItems) {
        $source = Join-Path -Path $InstallRoot -ChildPath $item
        $destination = Join-Path -Path $BackupRoot -ChildPath $item
        try {
            Copy-Item -LiteralPath $source -Destination $destination -Recurse -Force -ErrorAction Stop
        } catch {
            throw ("Не удалось сохранить {0} в backup: {1}. Установка не изменялась." -f $item, $_.Exception.Message)
        }
        Write-Host ("  Сохранено: {0}" -f $item)
    }

    $manifestLines = @(
        'v2Flux: резервная копия перед ручным обновлением'
        ('Создано: {0}' -f (Get-TimestampText -Format 'yyyy-MM-dd HH:mm:ss'))
        ('Папка установки: {0}' -f $InstallRoot)
        ('ZIP: {0}' -f $ZipPath)
        ('SHA-256 ZIP: {0}' -f $ActualHash)
        ('Сохранённые элементы: {0}' -f ($ExistingItems -join ', '))
    )
    $manifestPath = Join-Path -Path $BackupRoot -ChildPath 'BACKUP-INFO.txt'
    try {
        Set-Content -LiteralPath $manifestPath -Value $manifestLines -Encoding utf8 -ErrorAction Stop
    } catch {
        Write-Warning ("Не удалось записать {0}: {1}" -f $manifestPath, $_.Exception.Message)
    }
}

function Copy-OverwrittenFiles {
    <#
    .SYNOPSIS
        Копирует существующие файлы установки, которые будут перезаписаны,
        во временную папку для отката.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [object[]]$CopyItems,
        [Parameter(Mandatory = $true)]
        [string]$RollbackRoot
    )

    $existingItems = @($CopyItems | Where-Object { $_.Exists })
    if ($existingItems.Count -eq 0) {
        Write-Host '  Перезаписываемых файлов нет, временная копия не нужна.'
        return
    }

    try {
        New-Item -ItemType Directory -Path $RollbackRoot -Force -ErrorAction Stop | Out-Null
    } catch {
        throw ("Не удалось создать временную папку {0}: {1}. Установка не изменялась." -f $RollbackRoot, $_.Exception.Message)
    }

    foreach ($item in $existingItems) {
        $fileSystemRelative = $item.RelativePath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        $backupFile = Join-Path -Path $RollbackRoot -ChildPath $fileSystemRelative
        $parent = Split-Path -Parent -Path $backupFile
        if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
            New-Item -ItemType Directory -Path $parent -Force -ErrorAction Stop | Out-Null
        }
        try {
            Copy-Item -LiteralPath $item.DestinationPath -Destination $backupFile -Force -ErrorAction Stop
        } catch {
            throw ("Не удалось сохранить временную копию {0}: {1}. Установка не изменялась." -f $item.DestinationPath, $_.Exception.Message)
        }
    }
    Write-Host ("  Временная копия перезаписываемых файлов: {0}" -f $RollbackRoot)
}

#endregion


#region Staging и транзакционное копирование

function Initialize-Staging {
    <#
    .SYNOPSIS
        Готовит пустой staging. Старый staging удаляется только с -Force
        и только если его создал этот скрипт.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$StageRoot,
        [switch]$Force,
        [switch]$IsDryRun
    )

    $ownerMarker = $StageRoot + $script:StageMarkerSuffix

    if ($IsDryRun) {
        if (Test-Path -LiteralPath $StageRoot) {
            if (Test-Path -LiteralPath $ownerMarker -PathType Leaf) {
                Write-Host ("  Staging уже существует и создан этим скриптом: {0}" -f $StageRoot)
                Write-Host '  При реальном запуске понадобится -Force, чтобы пересоздать его.'
            } else {
                Write-Host ("  Staging уже существует и не помечен этим скриптом: {0}" -f $StageRoot)
                Write-Host '  При реальном запуске будет ошибка: укажите другой -StagePath.'
            }
        } else {
            Write-Host ("  Staging будет создан заново: {0}" -f $StageRoot)
        }
        return
    }

    if (Test-Path -LiteralPath $StageRoot) {
        if (-not (Test-Path -LiteralPath $StageRoot -PathType Container)) {
            throw ("StagePath существует и не является папкой: {0}" -f $StageRoot)
        }
        if (-not (Test-Path -LiteralPath $ownerMarker -PathType Leaf)) {
            throw ("Staging уже существует и не помечен как созданный этим скриптом: {0}. Укажите другой -StagePath или удалите папку вручную." -f $StageRoot)
        }
        if (-not $Force) {
            throw ("Staging уже существует: {0}. Передайте -Force, чтобы удалить его и распаковать ZIP заново." -f $StageRoot)
        }
        Write-Host ("Удаляю старый staging, созданный этим скриптом: {0}" -f $StageRoot)
        Remove-Item -LiteralPath $StageRoot -Recurse -Force -ErrorAction Stop
    }

    if (Test-Path -LiteralPath $ownerMarker) {
        Remove-Item -LiteralPath $ownerMarker -Force -ErrorAction Stop
    }

    New-Item -ItemType Directory -Path $StageRoot -Force -ErrorAction Stop | Out-Null

    $ownerLines = @(
        'v2Flux manual-update staging'
        ('Создано: {0}' -f (Get-TimestampText -Format 'yyyy-MM-dd HH:mm:ss'))
        ('PID: {0}' -f $PID)
    )
    try {
        Set-Content -LiteralPath $ownerMarker -Value $ownerLines -Encoding utf8 -ErrorAction Stop
    } catch {
        $markerError = $_
        try {
            Remove-Item -LiteralPath $StageRoot -Recurse -Force -ErrorAction Stop
        } catch {
            Write-Warning ("Не удалось удалить staging после ошибки: {0}" -f $StageRoot)
        }
        throw ("Не удалось пометить staging как созданный скриптом: {0}" -f $markerError.Exception.Message)
    }
}

function Remove-Staging {
    <#
    .SYNOPSIS
        Удаляет staging после успеха, только если это staging этого скрипта.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$StageRoot
    )

    $ownerMarker = $StageRoot + $script:StageMarkerSuffix
    if (Test-Path -LiteralPath $StageRoot) {
        if (-not (Test-Path -LiteralPath $ownerMarker -PathType Leaf)) {
            Write-Warning ("Staging не удалён: нет маркера владельца {0}" -f $ownerMarker)
            return
        }
        try {
            Remove-Item -LiteralPath $StageRoot -Recurse -Force -ErrorAction Stop
        } catch {
            Write-Warning ("Не удалось удалить staging {0}: {1}" -f $StageRoot, $_.Exception.Message)
            return
        }
    }

    if (Test-Path -LiteralPath $ownerMarker) {
        try {
            Remove-Item -LiteralPath $ownerMarker -Force -ErrorAction Stop
        } catch {
            Write-Warning ("Не удалось удалить маркер staging {0}: {1}" -f $ownerMarker, $_.Exception.Message)
        }
    }
}

function New-DirectoryTree {
    <#
    .SYNOPSIS
        Создаёт папку и недостающих родителей, запоминая созданное для отката.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [System.Collections.Generic.List[string]]$CreatedDirectories
    )

    if (Test-Path -LiteralPath $Path -PathType Container) {
        return
    }
    if (Test-Path -LiteralPath $Path -PathType Leaf) {
        throw ("Ожидалась папка, но найден файл: {0}" -f $Path)
    }

    $parent = Split-Path -Parent -Path $Path
    if (-not [string]::IsNullOrWhiteSpace($parent)) {
        New-DirectoryTree -Path $parent -CreatedDirectories $CreatedDirectories
    }

    New-Item -ItemType Directory -Path $Path -ErrorAction Stop | Out-Null
    $CreatedDirectories.Add($Path)
}

function Invoke-Rollback {
    <#
    .SYNOPSIS
        Удаляет новые файлы, восстанавливает перезаписанные из временной копии
        и убирает созданные папки. Возвращает список ошибок отката.
    #>
    param(
        [string[]]$NewFiles = @(),
        [object[]]$TouchedItems = @(),
        [string[]]$CreatedDirectories = @(),
        [Parameter(Mandatory = $true)]
        [string]$RollbackRoot
    )

    $errors = [System.Collections.Generic.List[string]]::new()

    $newFilesArray = @($NewFiles)
    $index = $newFilesArray.Count - 1
    while ($index -ge 0) {
        $newFile = $newFilesArray[$index]
        if (Test-Path -LiteralPath $newFile) {
            try {
                Remove-Item -LiteralPath $newFile -Force -ErrorAction Stop
            } catch {
                $errors.Add(("Не удалось удалить новый файл {0}: {1}" -f $newFile, $_.Exception.Message))
            }
        }
        $index--
    }

    $touchedArray = @($TouchedItems)
    $index = $touchedArray.Count - 1
    while ($index -ge 0) {
        $item = $touchedArray[$index]
        $fileSystemRelative = $item.RelativePath.Replace('/', [System.IO.Path]::DirectorySeparatorChar)
        $backupFile = Join-Path -Path $RollbackRoot -ChildPath $fileSystemRelative
        if (-not (Test-Path -LiteralPath $backupFile -PathType Leaf)) {
            $errors.Add(("Нет временной копии для {0}" -f $item.RelativePath))
        } else {
            try {
                $parent = Split-Path -Parent -Path $item.DestinationPath
                if (-not (Test-Path -LiteralPath $parent -PathType Container)) {
                    New-Item -ItemType Directory -Path $parent -Force -ErrorAction Stop | Out-Null
                }
                Copy-Item -LiteralPath $backupFile -Destination $item.DestinationPath -Force -ErrorAction Stop
            } catch {
                $errors.Add(("Не удалось восстановить {0}: {1}" -f $item.RelativePath, $_.Exception.Message))
            }
        }
        $index--
    }

    $directoriesArray = @($CreatedDirectories)
    $index = $directoriesArray.Count - 1
    while ($index -ge 0) {
        $directory = $directoriesArray[$index]
        if (Test-Path -LiteralPath $directory -PathType Container) {
            $children = @(Get-ChildItem -LiteralPath $directory -Force)
            if ($children.Count -eq 0) {
                try {
                    Remove-Item -LiteralPath $directory -Force -ErrorAction Stop
                } catch {
                    $errors.Add(("Не удалось удалить созданную папку {0}: {1}" -f $directory, $_.Exception.Message))
                }
            }
        }
        $index--
    }

    return @($errors)
}

function Remove-RollbackDirectory {
    <#
    .SYNOPSIS
        Удаляет временную папку отката, если она больше не нужна.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }
    try {
        Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
    } catch {
        Write-Warning ("Не удалось удалить временную папку {0}: {1}" -f $Path, $_.Exception.Message)
    }
}

function Invoke-CopyPlan {
    <#
    .SYNOPSIS
        Копирует файлы по плану. При ошибке восстанавливает перезаписанные
        файлы из временной копии и удаляет созданные.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [object[]]$CopyItems,
        [Parameter(Mandatory = $true)]
        [string]$RollbackRoot,
        [Parameter(Mandatory = $true)]
        [string]$DataBackupRoot
    )

    $touchedItems = [System.Collections.Generic.List[object]]::new()
    $newFiles = [System.Collections.Generic.List[string]]::new()
    $createdDirectories = [System.Collections.Generic.List[string]]::new()

    try {
        foreach ($item in $CopyItems) {
            $parent = Split-Path -Parent -Path $item.DestinationPath
            New-DirectoryTree -Path $parent -CreatedDirectories $createdDirectories

            if ($item.Exists) {
                $touchedItems.Add($item)
                Copy-Item -LiteralPath $item.SourcePath -Destination $item.DestinationPath -Force -ErrorAction Stop
                Write-Host ("  ~ {0}" -f $item.RelativePath)
            } else {
                $newFiles.Add($item.DestinationPath)
                Copy-Item -LiteralPath $item.SourcePath -Destination $item.DestinationPath -ErrorAction Stop
                Write-Host ("  + {0}" -f $item.RelativePath)
            }
        }
    } catch {
        $copyError = $_
        Write-Warning ("Копирование прервано: {0}" -f $copyError.Exception.Message)
        Write-Host 'Восстанавливаю ранее перезаписанные файлы...' -ForegroundColor Yellow

        $rollbackArguments = @{
            NewFiles = @($newFiles)
            TouchedItems = @($touchedItems)
            CreatedDirectories = @($createdDirectories)
            RollbackRoot = $RollbackRoot
        }
        try {
            $rollbackErrors = @(Invoke-Rollback @rollbackArguments)
        } catch {
            $rollbackErrors = @(("Откат прерван: {0}" -f $_.Exception.Message))
        }

        if ($rollbackErrors.Count -eq 0) {
            Remove-RollbackDirectory -Path $RollbackRoot
            throw ("Копирование не удалось. Изменения отменены, установка восстановлена. Резервная копия данных: {0}. Причина: {1}" -f $DataBackupRoot, $copyError.Exception.Message)
        }

        Write-Host 'Откат выполнен не полностью:' -ForegroundColor Red
        foreach ($rollbackError in $rollbackErrors) {
            Write-Host ("  ! {0}" -f $rollbackError) -ForegroundColor Red
        }
        throw ("Копирование не удалось, и откат выполнен не полностью. Не запускайте приложение. Временная копия: {0}. Резервная копия данных: {1}. Причина: {2}" -f $RollbackRoot, $DataBackupRoot, $copyError.Exception.Message)
    }

    Remove-RollbackDirectory -Path $RollbackRoot
}

#endregion


#region Версия и контрольная сумма

function Get-InstalledVersionText {
    <#
    .SYNOPSIS
        Читает первую строку README-WINDOWS.txt как подсказку о версии.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$InstallRoot
    )

    $readmePath = Join-Path -Path $InstallRoot -ChildPath 'README-WINDOWS.txt'
    if (-not (Test-Path -LiteralPath $readmePath -PathType Leaf)) {
        return ''
    }
    try {
        $line = Get-Content -LiteralPath $readmePath -TotalCount 1 -ErrorAction Stop
        if ($null -eq $line) {
            return ''
        }
        return ([string]$line).Trim()
    } catch {
        return ''
    }
}

function Get-ExpectedHashFromSums {
    <#
    .SYNOPSIS
        Находит в SHA256SUMS.txt строку именно для указанного имени ZIP.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$SumsPath,
        [Parameter(Mandatory = $true)]
        [string]$ArchiveName
    )

    if (-not (Test-Path -LiteralPath $SumsPath -PathType Leaf)) {
        throw ("Файл SHA256SUMS.txt не найден: {0}" -f $SumsPath)
    }

    $hashMatches = [System.Collections.Generic.List[string]]::new()
    foreach ($line in Get-Content -LiteralPath $SumsPath -Encoding utf8) {
        $trimmed = $line.Trim()
        if ($trimmed.Length -eq 0) {
            continue
        }
        if ($trimmed.StartsWith('#')) {
            continue
        }

        $parts = @($trimmed -split '\s+', 2)
        if ($parts.Count -ne 2) {
            continue
        }

        $hashPart = $parts[0].Trim().ToLowerInvariant()
        $namePart = $parts[1].Trim()
        if ($namePart.StartsWith('*')) {
            $namePart = $namePart.Substring(1)
        }
        $namePart = $namePart.Replace('\', '/')
        $leaf = [System.IO.Path]::GetFileName($namePart)
        if ([string]::Equals($leaf, $ArchiveName, [System.StringComparison]::OrdinalIgnoreCase)) {
            $hashMatches.Add($hashPart)
        }
    }

    if ($hashMatches.Count -eq 0) {
        throw ("В {0} нет строки для {1}." -f $SumsPath, $ArchiveName)
    }

    $distinctHashes = @($hashMatches | Sort-Object -Unique)
    if ($distinctHashes.Count -gt 1) {
        throw ("В {0} несколько разных хешей для {1}." -f $SumsPath, $ArchiveName)
    }

    $expected = [string]$distinctHashes[0]
    if ($expected -notmatch '^[0-9a-f]{64}$') {
        throw ("В {0} некорректный SHA-256 для {1}: {2}" -f $SumsPath, $ArchiveName, $expected)
    }
    return $expected
}

#endregion


#region Основной сценарий

function Invoke-ManualUpdate {
    <#
    .SYNOPSIS
        Выполняет проверки, backup, staging, копирование и печатает результат.
    #>
    param(
        [Parameter(Mandatory = $true)]
        [string]$ZipPath,
        [Parameter(Mandatory = $true)]
        [string]$InstallPath,
        [string]$SumsPath = '',
        [string]$ExpectedSha256 = '',
        [string]$StagePath = '',
        [string]$BackupPath = '',
        [switch]$KeepBackup,
        [switch]$ForceClose,
        [switch]$Force,
        [switch]$WhatIf,
        [switch]$DryRun
    )

    $isDryRun = $WhatIf.IsPresent -or $DryRun.IsPresent

    Write-Host 'v2Flux: помощник однократного ручного обновления' -ForegroundColor Cyan
    if ($isDryRun) {
        Write-Host 'Режим проверки: -WhatIf/-DryRun. Изменения не вносятся.' -ForegroundColor Yellow
    }

    if ([string]::IsNullOrWhiteSpace($ZipPath)) {
        throw 'Не задан -ZipPath.'
    }
    if ([string]::IsNullOrWhiteSpace($InstallPath)) {
        throw 'Не задан -InstallPath.'
    }

    $zipPathResolved = Get-NormalizedPath -Path $ZipPath
    if (-not (Test-Path -LiteralPath $zipPathResolved -PathType Leaf)) {
        throw ("ZIP не найден: {0}" -f $zipPathResolved)
    }

    if (-not (Test-Path -LiteralPath $InstallPath -PathType Container)) {
        throw ("Папка установки не найдена: {0}" -f $InstallPath)
    }
    $installRoot = Get-NormalizedPath -Path $InstallPath
    if (Test-IsRootPath -Path $installRoot) {
        throw ("InstallPath не может быть корнем диска: {0}" -f $installRoot)
    }
    $launcherPath = Join-Path -Path $installRoot -ChildPath $script:LauncherName
    if (-not (Test-Path -LiteralPath $launcherPath -PathType Leaf)) {
        throw ("В папке установки нет {0}: {1}" -f $script:LauncherName, $installRoot)
    }

    $installedVersion = Get-InstalledVersionText -InstallRoot $installRoot
    if ([string]::IsNullOrWhiteSpace($installedVersion)) {
        Write-Host 'Текущая версия: README-WINDOWS.txt не найден или пуст.' -ForegroundColor DarkGray
    } else {
        Write-Host ("Текущая версия: {0}" -f $installedVersion) -ForegroundColor DarkGray
    }

    $tempBase = $env:TEMP
    if ([string]::IsNullOrWhiteSpace($tempBase)) {
        $tempBase = [System.IO.Path]::GetTempPath()
    }
    $tempBase = Get-NormalizedPath -Path $tempBase
    if ([string]::IsNullOrWhiteSpace($StagePath)) {
        $StagePath = Join-Path -Path $tempBase -ChildPath 'v2flashl-manual-update'
    }
    $stageRoot = Get-NormalizedPath -Path $StagePath
    Confirm-SeparatePath -Name 'StagePath' -Path $stageRoot -InstallRoot $installRoot

    if ([string]::IsNullOrWhiteSpace($BackupPath)) {
        $installParent = Split-Path -Parent -Path $installRoot
        if ([string]::IsNullOrWhiteSpace($installParent)) {
            throw ("Не удалось определить родительскую папку установки: {0}" -f $installRoot)
        }
        $timestamp = Get-TimestampText -Format 'yyyyMMdd-HHmmss'
        $BackupPath = Join-Path -Path $installParent -ChildPath ('v2flashl-backup-' + $timestamp)
    }
    $backupRoot = Get-NormalizedPath -Path $BackupPath
    Confirm-SeparatePath -Name 'BackupPath' -Path $backupRoot -InstallRoot $installRoot
    Confirm-PathsDoNotOverlap `
        -FirstName 'StagePath' `
        -FirstPath $stageRoot `
        -SecondName 'BackupPath' `
        -SecondPath $backupRoot
    if (Test-PathUnderDirectory -BasePath $stageRoot -CandidatePath $zipPathResolved) {
        throw ("ZIP находится внутри StagePath: {0}. При пересоздании staging файл может быть удалён. Укажите другой -StagePath." -f $zipPathResolved)
    }
    $sumsPathResolved = ''
    if (-not [string]::IsNullOrWhiteSpace($SumsPath)) {
        $sumsPathResolved = Get-NormalizedPath -Path $SumsPath
        if (Test-PathUnderDirectory -BasePath $stageRoot -CandidatePath $sumsPathResolved) {
            throw ("SHA256SUMS.txt находится внутри StagePath: {0}. При пересоздании staging файл может быть удалён. Укажите другой -StagePath." -f $sumsPathResolved)
        }
    }
    if (Test-Path -LiteralPath $backupRoot) {
        throw ("Путь backup уже существует: {0}. Укажите другой -BackupPath или удалите его вручную." -f $backupRoot)
    }

    Write-Host 'Проверяю SHA-256...' -ForegroundColor DarkGray
    $zipHash = (Get-FileHash -LiteralPath $zipPathResolved -Algorithm SHA256).Hash.ToLowerInvariant()
    $expectedHashes = [System.Collections.Generic.List[string]]::new()

    if (-not [string]::IsNullOrWhiteSpace($ExpectedSha256)) {
        $expectedNormalized = $ExpectedSha256.Trim().ToLowerInvariant()
        if ($expectedNormalized -notmatch '^[0-9a-f]{64}$') {
            throw 'Некорректный -ExpectedSha256: нужен SHA-256 из 64 шестнадцатеричных символов.'
        }
        $expectedHashes.Add($expectedNormalized)
    }

    if (-not [string]::IsNullOrWhiteSpace($SumsPath)) {
        $archiveName = [System.IO.Path]::GetFileName($zipPathResolved)
        $sumsHash = Get-ExpectedHashFromSums -SumsPath $sumsPathResolved -ArchiveName $archiveName
        $expectedHashes.Add($sumsHash)
    }

    if ($expectedHashes.Count -eq 2 -and $expectedHashes[0] -ne $expectedHashes[1]) {
        throw 'ExpectedSha256 и строка в SHA256SUMS.txt расходятся между собой.'
    }
    foreach ($expectedHash in $expectedHashes) {
        if ($zipHash -ne $expectedHash) {
            throw ("SHA-256 не совпал. Ожидалось: {0}. Фактически: {1}. Установка не изменялась." -f $expectedHash, $zipHash)
        }
    }
    if ($expectedHashes.Count -gt 0) {
        Write-Host ("SHA-256 подтверждён: {0}" -f $zipHash) -ForegroundColor Green
    } else {
        Write-Host ("SHA-256 вычислен: {0}" -f $zipHash) -ForegroundColor Yellow
        Write-Host '  Ни -ExpectedSha256, ни -SumsPath не заданы: сверьте хеш вручную.' -ForegroundColor Yellow
    }

    Write-Host 'Проверяю структуру ZIP...' -ForegroundColor DarkGray
    $zipRelativePaths = @(Get-ZipFileList -Path $zipPathResolved)

    Assert-AppNotRunning -InstallRoot $installRoot -ForceClose:$ForceClose -IsDryRun:$isDryRun

    if ($isDryRun) {
        Initialize-Staging -StageRoot $stageRoot -IsDryRun

        $plan = New-UpdatePlan -InstallRoot $installRoot -RelativePaths $zipRelativePaths
        $planArguments = @{
            Plan = $plan
            InstallRoot = $installRoot
            StageRoot = $stageRoot
            BackupRoot = $backupRoot
            ZipPath = $zipPathResolved
            ActualHash = $zipHash
            IsDryRun = $true
        }
        Show-UpdatePlan @planArguments

        $existingData = @(Get-ExistingUserDataItems -InstallRoot $installRoot)
        Write-Host 'Резервная копия при реальном запуске:' -ForegroundColor Cyan
        Write-Host ("  Путь: {0}" -f $backupRoot)
        if ($existingData.Count -eq 0) {
            Write-Host '  Пользовательские данные не найдены: backup будет содержать только BACKUP-INFO.txt.'
        } else {
            Write-Host ("  Элементы: {0}" -f ($existingData -join ', '))
        }
        if ($existingData -notcontains 'guiConfigs') {
            Write-Warning 'Папка guiConfigs не найдена. Если данные перенесены в %LOCALAPPDATA%, сохраните их отдельно.'
        }

        Write-Host ''
        Write-Host 'Проверка завершена. Изменения не вносились.' -ForegroundColor Green
        Write-Host 'Перед реальным запуском закройте v2Flux. Для обновления повторите команду без -WhatIf/-DryRun.'
        return
    }

    Initialize-Staging -StageRoot $stageRoot -Force:$Force
    $success = $false
    try {
        Write-Host 'Распаковываю ZIP в staging...' -ForegroundColor DarkGray
        try {
            Expand-Archive -LiteralPath $zipPathResolved -DestinationPath $stageRoot -ErrorAction Stop
        } catch {
            throw ("Не удалось распаковать ZIP в staging: {0}" -f $_.Exception.Message)
        }

        $releaseRoot = Get-ReleaseRoot -StageRoot $stageRoot
        Test-ReleaseContents -ReleaseRoot $releaseRoot -ExpectedRelativePaths $zipRelativePaths

        $plan = New-UpdatePlan -InstallRoot $installRoot -RelativePaths $zipRelativePaths -SourceRoot $releaseRoot
        $planArguments = @{
            Plan = $plan
            InstallRoot = $installRoot
            StageRoot = $stageRoot
            BackupRoot = $backupRoot
            ZipPath = $zipPathResolved
            ActualHash = $zipHash
            IsDryRun = $false
        }
        Show-UpdatePlan @planArguments

        $existingData = @(Get-ExistingUserDataItems -InstallRoot $installRoot)
        Write-Host 'Создаю резервную копию пользовательских данных...' -ForegroundColor Cyan
        if ($existingData.Count -eq 0) {
            Write-Host '  Пользовательские данные не найдены: backup будет содержать только BACKUP-INFO.txt.' -ForegroundColor Yellow
        } else {
            Write-Host ("  Элементы: {0}" -f ($existingData -join ', '))
        }
        if ($existingData -notcontains 'guiConfigs') {
            Write-Warning 'Папка guiConfigs не найдена. Если данные перенесены в %LOCALAPPDATA%, сохраните их отдельно.'
        }

        Copy-UserDataBackup `
            -InstallRoot $installRoot `
            -BackupRoot $backupRoot `
            -ZipPath $zipPathResolved `
            -ActualHash $zipHash `
            -ExistingItems $existingData
        Write-Host ("Резервная копия: {0}" -f $backupRoot) -ForegroundColor Green

        $rollbackRoot = Join-Path -Path $tempBase -ChildPath ('v2flashl-manual-update-rollback-' + [guid]::NewGuid().ToString('N'))
        if (Test-PathUnderDirectory -BasePath $installRoot -CandidatePath $rollbackRoot) {
            throw ("Временная папка отката оказалась внутри установки: {0}" -f $rollbackRoot)
        }

        Write-Host ''
        Write-Host 'Сохраняю временную копию перезаписываемых файлов...' -ForegroundColor Cyan
        try {
            Copy-OverwrittenFiles -CopyItems $plan.CopyItems -RollbackRoot $rollbackRoot
        } catch {
            Remove-RollbackDirectory -Path $rollbackRoot
            throw
        }

        Write-Host ''
        Write-Host 'Копирую файлы...' -ForegroundColor Cyan
        Invoke-CopyPlan -CopyItems $plan.CopyItems -RollbackRoot $rollbackRoot -DataBackupRoot $backupRoot

        $success = $true

        Write-Host ''
        Write-Host 'Обновление завершено.' -ForegroundColor Green
        Write-Host ("  Скопировано файлов: {0}" -f $plan.CopyItems.Count)
        Write-Host ("  Оставлено без изменений файлов bin\: {0}" -f $plan.KeptItems.Count)
        if ($plan.ProtectedItems.Count -gt 0) {
            Write-Host ("  Пропущены защищённые данные из ZIP: {0}" -f ($plan.ProtectedItems -join ', '))
        }
        if ($KeepBackup) {
            Write-Host '  Резервная копия сохранена (-KeepBackup).'
        } else {
            Write-Host '  Резервная копия сохранена (по умолчанию).'
        }
        Write-Host ("  Путь backup: {0}" -f $backupRoot)
        Write-Host ''
        Write-Host 'Проверьте версию перед работой:' -ForegroundColor Cyan
        Write-Host '  – 8.0.5.7 и новее: «Помощь → О программе».'
        Write-Host '  – 8.0.5.6 и старше: первая строка README-WINDOWS.txt в папке установки.'
        Write-Host ''
        Write-Host 'Приложение не запускалось автоматически. Запустите его вручную:' -ForegroundColor Cyan
        Write-Host ("  {0}" -f $launcherPath)
        Write-Host ''
        Write-Host 'Если что-то пошло не так, закройте приложение и восстановите данные из backup.' -ForegroundColor Yellow
    } finally {
        if ($success) {
            Remove-Staging -StageRoot $stageRoot
        } else {
            Write-Host ("Staging оставлен для диагностики: {0}" -f $stageRoot) -ForegroundColor Yellow
        }
    }
}

#endregion


$scriptArguments = @{
    ZipPath = $ZipPath
    InstallPath = $InstallPath
    SumsPath = $SumsPath
    ExpectedSha256 = $ExpectedSha256
    StagePath = $StagePath
    BackupPath = $BackupPath
    KeepBackup = $KeepBackup
    ForceClose = $ForceClose
    Force = $Force
    WhatIf = $WhatIf
    DryRun = $DryRun
}

try {
    Invoke-ManualUpdate @scriptArguments
} catch {
    Write-Host ''
    Write-Host ("ОШИБКА: {0}" -f $_.Exception.Message) -ForegroundColor Red
    Write-Host 'Скрипт остановлен. Прочитайте сообщение выше.' -ForegroundColor Yellow
    exit 1
}
