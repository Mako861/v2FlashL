# Выпуск v2FlashL: Windows → контейнер → Windows

**Весь Git – на Windows:** коммит, тег и push. **Контейнер только тестирует и собирает.** Результат появляется в общей папке; на Windows остаётся проверить и опубликовать те же ZIP. GitHub Actions для этого не нужен.

## 1. Windows: подготовить коммит и тег

Откройте PowerShell в общей папке Git-репозитория `v2FlashL`. Контейнер должен видеть **эту же копию**, включая `.git`. Проверьте ветку и список правок:

```powershell
git --no-pager status --short --branch --untracked-files=all
git var GIT_AUTHOR_IDENT
```

Для выпуска работайте на `master`. Если Git не знает автора, настройте его один раз в этом репозитории:

```powershell
git config --local user.name (Read-Host 'Имя автора Git')
git config --local user.email (Read-Host 'Email автора Git')
git var GIT_AUTHOR_IDENT
```

Для нового выпуска поднимите [версию проекта](../../v2rayN/Directory.Build.props) и согласуйте [отображаемую версию](../../v2rayN/ServiceLib/V2FlashL/V2FlashLConstants.cs). Например: `8.0.5.3` и `8.0.5-03`. Старый тег не переиспользуйте.

Если в `git status` только нужные изменения, подготовьте их к коммиту:

```powershell
git add -A
if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить файлы.' }
git --no-pager diff --cached --stat
git --no-pager diff --cached --check
if ($LASTEXITCODE -ne 0) { throw 'Проверка индекса не прошла.' }
```

`git add -A` включает новые файлы, правки и удаления. Не запускайте его, если в списке есть чужие правки, локальные данные или учётные данные. Если размер и состав коммита ожидаемые, зафиксируйте релиз:

```powershell
[xml]$props = Get-Content -Raw -LiteralPath 'v2rayN\Directory.Build.props'
$version = $props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
$tag = "v$version"
if ($tag -notmatch '^v\d+(\.\d+){3}$') { throw 'Нужна четырёхчастная версия, например 8.0.5.3.' }
git show-ref --verify --quiet "refs/tags/$tag"
if ($LASTEXITCODE -eq 0) { throw "Тег $tag уже существует. Поднимите версию." }

git commit -m "release: v2FlashL $version"
if ($LASTEXITCODE -ne 0) { throw 'Коммит не создан. Тег не ставим.' }
git submodule update --init --recursive
if ($LASTEXITCODE -ne 0) { throw 'Не удалось подготовить подмодули.' }
if (git status --porcelain) { throw 'После коммита остались правки. Тег не ставим.' }
git tag -a $tag -m "v2FlashL $version"
if ($LASTEXITCODE -ne 0) { throw 'Тег не создан. Сборку не начинаем.' }
```

Для обычной отправки кода сделайте коммит с описанием правок и `git push origin master`. Версия, тег и сборка для этого не нужны.

## 2. Контейнер: тесты и сборка четырёх ZIP

Скрипт ниже читает уже созданный на Windows тег. Если тег не стоит на текущем коммите или есть незакоммиченные правки, сборка не начнётся. Контейнер не создаёт коммитов и тегов, не выполняет push и не требует логина в GitHub.

```bash
(
    set -e
    export GIT_OPTIONAL_LOCKS=0
    cd /workspace/many-things/v2RayMutagen/v2FlashL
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

Откройте PowerShell **в папке готового выпуска**. Нужны Git, Python 3.11+ и авторизованный GitHub CLI (`gh auth login`, если не входили).

```powershell
$dist = (Get-Location).Path
$tag = Split-Path -Leaf $dist
python .\publish.py --dist $dist --expect-tag $tag --dry-run
if ($LASTEXITCODE -ne 0) { throw 'Комплект не прошёл проверку.' }
```

Проверьте примечания и запустите подходящий Windows ZIP из отдельной тестовой папки. Пока обновление с предыдущей версии не проверено, предлагайте ручную установку. Когда комплект принят:

```powershell
git push origin master
if ($LASTEXITCODE -ne 0) { throw 'Код не отправлен. Релиз остановлен.' }
git push origin "refs/tags/$tag"
if ($LASTEXITCODE -ne 0) { throw 'Тег не отправлен. Релиз остановлен.' }
python .\publish.py --dist $dist --expect-tag $tag --publish
if ($LASTEXITCODE -ne 0) { throw 'Проверьте на GitHub, не остался ли черновик.' }
gh release view $tag --repo Mako861/v2FlashL
```

Если Git отклонил push, не делайте force-push. Если итоговый коммит поменялся, соберите новый комплект под новым тегом. Сам push ничего не публикует: публикатор сверяет тег GitHub с коммитом в манифесте, загружает файлы в черновик и делает его публичным только после успешной загрузки.
