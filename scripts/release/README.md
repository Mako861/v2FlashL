# Выпуск v2FlashL: Windows → контейнер → Windows

**Весь Git – на Windows:** коммит, тег и push. **Контейнер только тестирует и собирает.** Результат появляется в общей папке; на Windows остаётся проверить и опубликовать те же ZIP. GitHub Actions для этого не нужен.

## 1. Windows: подготовить коммит и тег

Откройте PowerShell 7 в общей папке Git-репозитория `v2FlashL`. Контейнер должен видеть **эту же копию**, включая `.git`.

В начале работы включите строгий режим ошибок: дальше любая неудачная команда сразу останавливает сценарий, поэтому проверять `$LASTEXITCODE` вручную не нужно.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

Set-Location -LiteralPath (git rev-parse --show-toplevel)
git --no-pager status --short --branch --untracked-files=all
```

Автора Git настраивать не нужно: коммиты и теги делает Windows, где уже настроены аккаунт и авторизация. Контейнер ничего не коммитит.

Для нового выпуска поднимите [версию проекта](../../v2rayN/Directory.Build.props) и согласуйте [отображаемую версию](../../v2rayN/ServiceLib/V2FlashL/V2FlashLConstants.cs). Например: `8.0.5.6` и `8.0.5-06`. Старый тег не переиспользуйте.

Если в `git status` только нужные изменения, подготовьте их к коммиту:

```powershell
git add -A
git --no-pager diff --cached --stat
git --no-pager diff --cached --check
```

`git add -A` включает новые файлы, правки и удаления. Не запускайте его, если в списке есть чужие правки, локальные данные или учётные данные. Если состав коммита ожидаемый, зафиксируйте релиз:

```powershell
$props   = [xml](Get-Content -Raw -LiteralPath 'v2rayN/Directory.Build.props')
$version = [string]$props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
if ($version -notmatch '^\d+(\.\d+){3}$') { throw "Нужна четырёхчастная версия, сейчас: '$version'" }
$tag = "v$version"
if (git tag --list $tag) { throw "Тег $tag уже существует: поднимите версию." }

git commit -m "release: v2FlashL $version"
git submodule update --init --recursive
if (git status --porcelain) { throw 'После коммита остались правки: тег не ставим.' }
git tag -a $tag -m "v2FlashL $version"

git --no-pager log -1 --oneline
git rev-parse --short HEAD
git rev-parse --short "$tag^{}"
```

Две последние строки должны совпасть – тег стоит на текущем коммите. Для обычной отправки кода сделайте коммит с описанием правок и `git push origin master`. Версия, тег и сборка для этого не нужны.

## 2. Контейнер: тесты и сборка четырёх ZIP

Скрипт ниже читает уже созданный на Windows тег. Если тег не стоит на текущем коммите или есть незакоммиченные правки, сборка не начнётся. Контейнер не создаёт коммитов и тегов, не выполняет push и не требует логина в GitHub.

```bash
(
    set -e
    export GIT_OPTIONAL_LOCKS=0
    cd "$(git rev-parse --show-toplevel)"
    tag="v$(python3 -c 'from xml.etree import ElementTree as ET; print(ET.parse("v2rayN/Directory.Build.props").findtext("./PropertyGroup/Version"))')"
    dist="artifacts/release/$tag"

    if ! tagged_commit=$(git rev-parse --verify --quiet "refs/tags/$tag^{commit}") ||
       [[ "$tagged_commit" != "$(git rev-parse HEAD)" || -n "$(git status --porcelain)" ]]; then
        printf 'На Windows подготовьте чистый коммит с тегом %s.\n' "$tag" >&2
        exit 1
    fi
    python3 -m unittest discover -s scripts/release -p 'test_*.py'
    dotnet test --project v2rayN/ServiceLib.Tests -c Release
    dotnet test --project v2rayN/V2FlashL.Tests -c Release
    python3 scripts/release/build.py --require-tag --expect-tag "$tag" --dist "$dist"
    python3 scripts/release/publish.py --dist "$dist" --expect-tag "$tag" --dry-run
    cp scripts/release/publish.py "$dist/publish.py"
    printf '\nГОТОВО К ПРОВЕРКЕ НА WINDOWS: %s/%s\n' "$PWD" "$dist"
)
```

Переходите к следующему шагу только после строки **«ГОТОВО К ПРОВЕРКЕ НА WINDOWS»**. В общей папке `v2FlashL/artifacts/release/<тег>/` лежат четыре ZIP (Windows и Linux, x64 и arm64), суммы, манифест, примечания и публикатор. Внешняя папка `release/` не нужна. Если сборка упала, исправьте причину: тот же чистый коммит можно собрать повторно без создания тега; при уже существующей выходной папке укажите новый `dist`.

## 3. Windows: проверить и опубликовать

Откройте PowerShell 7 **в папке готового выпуска**: в Проводнике перейдите в неё и в адресной строке введите `pwsh`. Нужны Git, Python 3.11+ (`python --version`) и авторизованный GitHub CLI (`gh auth login`, если не входили). Тег берётся из имени папки, вводить его вручную не нужно.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$dist = (Get-Location).Path
$tag  = Split-Path -Leaf $dist
if ($tag -notmatch '^v\d+(\.\d+){3}$') {
    throw "Откройте PowerShell в папке выпуска вида v8.0.5.6, а не в: $dist"
}

python .\publish.py --dist $dist --expect-tag $tag --dry-run
```

Скрипт остановится с понятной ошибкой, если вы оказались не в папке выпуска. Если Python в PATH не найден, используйте `py -3 .\publish.py ...` или полный путь к `python.exe`. Проверьте примечания и запустите подходящий Windows ZIP из отдельной тестовой папки. Пока обновление с предыдущей версии не проверено, предлагайте ручную установку. Когда комплект принят:

```powershell
git push origin master
git push origin "refs/tags/$tag"
python .\publish.py --dist $dist --expect-tag $tag --publish
# Обязательная независимая проверка после публикации:
python .\publish.py --dist $dist --expect-tag $tag --verify-release
```

Публикатор сверяет тег GitHub с коммитом в манифесте, создаёт или повторно использует черновик, загружает каждый файл отдельно и проверяет через GitHub API наличие и размеры всех четырёх ZIP, сумм и манифеста. Только после проверки он публикует черновик как latest. Повторная команда `--verify-release` ничего не изменяет и проверяет тот же комплект через GitHub API. **Не считайте релиз готовым только по наличию manifest и sums** – для обновления обязательны все четыре ZIP правильного размера.

Если публикация прервалась или проверка обнаружила неполный релиз, сохраните исходный полный локальный комплект и проверьте список ошибок. Затем, при наличии разрешения на изменение релиза, выполните:

```powershell
python .\publish.py --dist $dist --expect-tag $tag --repair
python .\publish.py --dist $dist --expect-tag $tag --verify-release
```

`--repair` показывает план, догружает недостающие или неверные файлы и повторно проверяет комплект. Черновик публикуется только после успешной проверки; для уже опубликованного релиза статус latest не меняется. При ошибке черновик остаётся черновиком, а ранее опубликованный неполный релиз требует повторного исправления. Проверка размеров не заменяет проверку SHA-256 скачанных файлов.

Если Git отклонил push, не делайте force-push. Если итоговый коммит поменялся, соберите новый комплект под новым тегом. Сам push ничего не публикует.
