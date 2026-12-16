# Навигация и проверка VostokMod

## Карта файлов

[Протокол снега и сетевые проверки VostokNet16](design/vostok-net16.md) — WeatherNetwork.Hybrid.cs, SnowJournal.cs, SnowLink.cs, SnowReconciliation.cs, SnowCheckpoint.cs, SnowDatagrams.cs.

| Задача | Куда смотреть |
| --- | --- |
| Загрузка пакета, регистрация и жизненный цикл | `filelist.xml` регистрирует контент. `PluginInfo.xml` указывает загружаемые DLL. `Source/Shared/VostokPlugin.cs` собирает модули, `Source/Shared/Core/ModuleHost.cs` ведёт их жизненный цикл. |
| Сеть, сохранения и пути ресурсов | `Source/Shared/Core/VostokNet.cs`, `Source/Shared/Net/` и файлы `*Wire.cs` нужной подсистемы. `Source/Shared/Core/ModStorage.cs` ведёт пути сохранений. `Source/Shared/Core/ModAssetPath.cs` и `ModAssets.cs` отвечают за пути ресурсов. |
| Погода, снег и температура | `Source/Shared/Weather/Game/WeatherModule.cs` и `Source/Shared/Weather/Snow/`. Клиентская отрисовка в `Source/Client/Weather/`, конфиг в `Content/Weather/weather.xml`. Температура в `Source/Shared/Thermal/Game/ThermalModule.cs` и `Content/Thermal/`. |
| Транспорт | `Source/Shared/Vehicles/VehiclesModule.cs`, затем нужный каталог в `Source/Shared/Vehicles/BOV/` (например, `Core`, `Physics`, `Animation`). Клиентские эффекты и ввод в `Source/Client/Vehicles/BOV/`, определения и модели в `Content/Vehicles/Data/`, предметы в `Content/Vehicles/Items/`. |
| Катсцены | `Source/Shared/Cinematics/Game/CinematicModule.cs` и `CinematicHost.cs`, затем `Source/{Client,Server}/Cinematics/`. Сценарии и схема в `Content/Cinematics/`, маркеры в `Content/Items/Cinematics/`. |
| HUD, меню и графика | `Source/Client/Hud/`, `Source/Client/Menu/`, `Source/Client/Rendering/`. Стиль в `Content/UI/style.xml`, исходники эффектов в `Shaders/*.fx` и `Content/Vehicles/Shaders/`. |
| Терминалы, принтеры, документы и игровые механики | `Source/Shared/Pc/Game/PcModule.cs`, `Source/Server/Pc/`, приложения в `Source/Client/Xp/Apps/`, документы в `Source/Shared/Docs/`. Для Auth, Med, Life, Inv, Paper и других механик ищи одноимённый каталог в `Source/Shared/`, затем его часть в `Source/Client/` или `Source/Server/`. |
| Предметы и локализация | `Content/Items/`, `Content/Texts/{Russian,English}/` и `Content/Vehicles/Texts/`. Поиск ссылки начинай с `identifier` или ключа текста. |
| Диагностика | `vostok_status` показывает загруженные модули и ошибки. Профилирование и захват данных в `Source/Shared/Diagnostics/`, клиентская часть в `Source/Client/Diagnostics/`. |

Короткие имена рядом с полным путём относятся к тому же каталогу. Фигурные скобки в карте перечисляют варианты пути.

## Локальный индекс C#

Из корня мода запроси Graphify по конкретному классу или цепочке вызовов. Статический индекс покрывает исходники. Динамические Harmony-патчи, сетевую диспетчеризацию и XML проверяй по исходным файлам.

```powershell
$index = 'C:/Users/Admin/Documents/Codex/ProjectIndexes/VostokMod'
graphify path 'VostokPlugin.Init()' 'ModuleHost.Attach()' --graph "$index/graphify-out/graph.json"
```

Для запроса по одному символу используй `graphify query` с точным `--seed`, `--depth 1` и небольшим `--budget`. Если нужны только пути, выведи несколько строк результата через `Select-Object -First`: Graphify может включить рёбра сверх бюджета. Если индекс устарел после изменений C#, обнови его командой `graphify extract . --out $index --code-only --max-workers 4`. Используй `rg` для точных совпадений, XML и подтверждения найденных связей.

## Работа в Codex

В приложении Codex выбери папку VostokMod как проект. Режим Local работает в текущей копии мода вместе с её незакоммиченными изменениями. Для запуска CLI из другого каталога используй команду ниже.

```powershell
codex -C 'C:\Steam\steamapps\common\Barotrauma\LocalMods\VostokMod'
```

Codex загружает `AGENTS.md` из корня Git. Для сборки нужны PowerShell 7, SDK .NET 8 или новее и локальная Barotrauma с LuaCs. Сборка готовит ссылки из DLL установленной игры. В рабочем дереве Git вне `LocalMods/` задай `GamePath` в окружении или передай `-p:GamePath=путь_к_игре` при вызове `dotnet build`.

## Проверка правок

Из корня мода в PowerShell. Для `-OutputDirectory` укажи доступный на запись каталог вне мода. Скрипт хранит полный лог и DLL в отдельном каталоге каждого запуска.

```powershell
& ./tools/Verify-Vostok.ps1 -Check Xml
& ./tools/Verify-Vostok.ps1 -Check Both -OutputDirectory 'D:/_AgentArtifacts/runs/scratch/VostokMod/checks'
```

- `Xml` проверяет `filelist.xml`, `PluginInfo.xml` и их локальные ссылки `%ModDir%`. Изменённые XML контента проверяй дополнительно по их схеме или потребителю.
- `Client`, `Server` и `Both` собирают выбранные цели в конфигурации Release. `-BuildProject` позволяет указать отдельно восстановленный вспомогательный проект с параметром `Flavor`.
- `tools/Build-Vostok.ps1` копирует собранные DLL в `Windows/`. После установки проверенной DLL сверь путь пакета и MVID в строке `VostokMod assembly`. Воспроизведи сценарий в игре. Для сетевого изменения проверь клиент с выделенным сервером.
- Для Harmony проверь сигнатуру в установленной сборке и освобождение состояния в `RoundEnd` или `Release`. Для HLSL уточни загружаемые профили `*.mgfxo` для DX11 и OpenGL.

- Для C-4310 запусти `dotnet run --project tools/SnowVerify -c Release -- --tyres`. Проверки охватывают массу, пробуксовку, перекрытие шин, репликацию и выделения памяти. Сценарии `--truck-sp <каталог>` и `--truck-mp <каталог>` сохраняют PNG и измерения Pass 1 в отдельных каталогах. Для MP нужны выделенный сервер и два клиента на изолированном стенде. Сверка MVID и хеша работает с DLL из `Windows/Client` или с путём в `VOSTOK_STAGED_CLIENT_DLL` и копией той же сборки на стенде.
- Для проверки в игре используй `Tools/run_isolated_game.ps1` из каталога установленной Barotrauma. Скрипт принимает каталог песочницы, список пакетов и путь к сборкам. Перед запуском сверь доступные параметры.
- Для проверки прибытия Ми-8 запусти VostokSnowVerify с аргументами `--intro-sp <каталог>`. Сценарий добавляет пассажира в пустую песочницу, фиксирует этапы полёта и проверяет возврат управления. Для общего обзора используй `--review-sp <каталог>` и `--review-mp <каталог>`. В `live_status.json` смотри `frameCosts` и `weatherTimings.TotalDraw`. При позднем подключении сравнивай блоки одной ревизии в `mp_late_join_report.json`.
- Для отдельной сборки шейдеров запусти `./tools/Build-Vostok.ps1 -ShadersOnly -OutputRoot D:/_AgentArtifacts/runs/scratch/VostokMod/shaders`. Скрипт собирает все `*.fx` из `Shaders/` и `Content/Vehicles/Shaders/` под DX11 и OpenGL, проверяет заголовки MGFX v8 и только затем копирует результаты в мод.
