# Выпуск v2Flux: коммит и публикация

Инструкция только для того, что делаете вы. Подготовка release note, тесты и
сборка – в [AGENT.md](AGENT.md).

**Git – на Windows:** коммит, тег и push делаете вы. Контейнер или агент
тестирует и собирает ZIP. Публикация также выполняется с Windows.

## Сценарий «давай сделаем релиз»

1. Агент готовит release note, версию и комплект. Вы читаете release note и
   diff. До коммита не меняйте файлы, из которых собрана версия.
2. Сделайте коммит, поставьте тег и отправьте изменения в GitHub (ниже). Если
   агент уже сделал локальный коммит и тег по вашей просьбе, проверьте их и
   отправьте.
3. После push агент или контейнер собирает из тега чистый комплект
   `artifacts/release/<тег>/`: четыре ZIP, `SHA256SUMS.txt`,
   `release-manifest.json`, `publish.py` и `RELEASE_NOTES.md`. Команды сборки
   и проверки – в [AGENT.md](AGENT.md).
4. Опубликуйте комплект и обязательно выполните `--verify-release` (ниже).

### Формат release note

Release note готовит агент. При проверке достаточно убедиться, что он
начинается с русской и английской таблиц скачивания, а после них идут
патч-ноты, ограничения и шаги обновления. Полные правила и шаблон – в
[AGENT.md](AGENT.md#формат-release-note).

## Коммит, тег и push

Откройте PowerShell 7 в общей папке Git-репозитория `v2Flux`.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Set-Location -LiteralPath (git rev-parse --show-toplevel)
git --no-pager status --short --branch --untracked-files=all
```

Проверьте список изменений: в нём не должно быть чужих правок, локальных
данных и учётных данных.

### Если коммит ещё не сделан

```powershell
$props   = [xml](Get-Content -Raw -LiteralPath 'v2rayN/Directory.Build.props')
$version = [string]$props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+(\.\d+){3}$') {
    throw "Нужна четырёхчастная версия, сейчас: '$version'"
}

$tag = "v$version"
if (git tag --list $tag) {
    throw "Тег $tag уже существует: поднимите версию."
}

git add -A
git --no-pager diff --cached --stat
git --no-pager diff --cached --check
git commit -m "release: v2Flux $version"
git submodule update --init --recursive
if (git status --porcelain) {
    throw 'После коммита остались правки: тег не ставим.'
}
git tag -a $tag -m "v2Flux $version"

git push origin master
git push origin $tag

git --no-pager log -1 --oneline
git rev-parse --short HEAD
git rev-parse --short "$tag^{}"
```

Две последние строки должны совпасть: тег стоит на текущем коммите.

### Если агент уже сделал коммит и тег

Проверьте, что тег указывает на текущий коммит, и отправьте ветку с тегом:

```powershell
$props   = [xml](Get-Content -Raw -LiteralPath 'v2rayN/Directory.Build.props')
$version = [string]$props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$tag     = "v$version"

git --no-pager status --short --branch --untracked-files=all
git --no-pager log -1 --oneline
git rev-parse --short HEAD
git rev-parse --short "$tag^{}"

git push origin master
git push origin $tag
```

Если две строки с `rev-parse` не совпали, тег стоит не на том коммите: не
отправляйте его, а разберитесь с коммитом. Если итоговый коммит изменился,
нужна новая сборка под тем же тегом.

## Публикация и проверка

Готовый комплект лежит в `v2Flux/artifacts/release/<тег>/`. Откройте
PowerShell 7 в папке готового выпуска (например, `v8.0.5.12`).

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$dist = (Get-Location).Path
$tag  = Split-Path -Leaf $dist
if ($tag -notmatch '^v\d+(\.\d+){3}$') {
    throw "Откройте PowerShell в папке выпуска вида v8.0.5.12, а не в: $dist"
}

python .\publish.py --dist $dist --expect-tag $tag --dry-run
```

Для доступа к GitHub выберите один вариант:

- **GitHub CLI:** установите `gh` и выполните `gh auth login`. Если `gh`
  установлен, но не найден в PATH, задайте `$env:GH_PATH`.
- **Токен:** создайте fine-grained токен с разрешением Contents: read/write и
  задайте его только в текущем сеансе PowerShell:

  ```powershell
  $env:GH_TOKEN = "…"
  ```

Тег уже должен быть отправлен в GitHub (раздел выше). `--dry-run` проверяет
комплект локально и не обращается к GitHub.

Опубликуйте и проверьте:

```powershell
$PublishArgs = @(
    '.\publish.py'
    '--dist'
    $dist
    '--expect-tag'
    $tag
)

python @PublishArgs --publish
python @PublishArgs --verify-release
```

`--publish` загружает файлы в черновик, проверяет ассеты и только затем
публикует релиз как latest. Если релиз уже опубликован, команда остановится –
выполните только `--verify-release`. При найденных расхождениях:

```powershell
python @PublishArgs --repair
python @PublishArgs --verify-release
```

Если публикация прервалась и остался черновик, повторите `--publish`. Не
делайте force-push: если коммит изменился, соберите новый комплект под новым
тегом. После публикации проверьте, что релиз содержит все четыре ZIP,
`SHA256SUMS.txt` и `release-manifest.json`, и по возможности проверьте
обновление с предыдущей версии.

## Обновление кода без выпуска

```powershell
git add -A
git commit -m "fix: краткое описание"
git push origin master
```

Версия и тег не меняются, релиз не создаётся. Сам по себе push ничего не
публикует.

Всё остальное – подготовка release note, тесты, сборка до коммита и из тега,
экспериментальные сборки – в [AGENT.md](AGENT.md).
