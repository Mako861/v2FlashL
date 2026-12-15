# v2Flux

v2Flux – форк [v2RayN](https://github.com/2dust/v2rayN) на Avalonia с TUN и поддержкой связки Mihomo + Xray для управляемых профилей.

## Скачать

[Релизы v2Flux](https://github.com/Mako861/v2Flux/releases). Выберите ZIP для своей ОС и архитектуры:

| Платформа | Архив |
| --- | --- |
| Windows x64 | `v2FlashL-windows-64-desktop.zip` |
| Windows arm64 | `v2FlashL-windows-arm64-desktop.zip` |
| Linux x64 | `v2FlashL-linux-64.zip` |
| Linux arm64 | `v2FlashL-linux-arm64.zip` |

Распакуйте в отдельную папку и запустите `v2rayN.exe` (Windows) или `./v2rayN` (Linux; сохраняйте права при распаковке). Ядра, geodata и .NET runtime входят в архив. Контрольные суммы рядом с ZIP предназначены для проверки целостности, а не для проверки цифровой подписи. WPF, WebAPI и macOS не входят в этот канал.

## Разработка и выпуск

[Единый гайд выпуска](scripts/release/README.md): сценарий «давай сделаем релиз» (агент готовит release note и сборку, пользователь проверяет и коммитит), а также ручной порядок из чистого тега: коммит, тег и публикация на Windows, тесты и сборка в контейнере. Ручная подготовка бинарников не требуется.

Базовый проект: [v2RayN](https://github.com/2dust/v2rayN). Лицензия: [GPL-3.0](LICENSE).
