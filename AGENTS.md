# VostokMod

Работай из `D:\VostokMod` в PowerShell 7. Перед изменениями прочитай `git status -sb`.
Сохраняй чужую работу. Не выполняй `git reset --hard` и массовое удаление файлов.
**Запрещён git push**, включая ветки и теги. Не перемещай опубликованные теги.
Не трогай `checkpoint/pre-astra-overhaul`. Все контрольные точки локальные.

## Карта доменов

Открывай только справочник по текущей задаче. Для остальных точек входа есть [карта](docs/CODEX-MAP.md).

- [2.5D-снег](docs/architecture/lighting_and_snow.md) живёт в `Source/Shared/Weather/Snow/`.
  SnowField и SnowContacts меняют состояние. SnowSurfaceRenderer передаёт профиль в `Shaders/snow.fx`.
  Pass 0 рисует слой за объектами. Pass 1 закрывает погружённые части спереди.
- [3D-техника](docs/architecture/3d_vehicles.md) использует `Source/Client/Vehicles/BOV/Presentation/`.
  Начни с VehicleMeshRenderer, VehicleMeshPose и VehicleMeshLighting.
  Данные лежат в `Content/Vehicles/Items/Authored/`, контракт в VehicleMeshContract.cs.
- [Свет](docs/architecture/lighting_and_snow.md) проходит через `Source/Client/Weather/WeatherLight.cs`,
  SkyLightRenderer, `Shaders/skylight.fx` и нативный LightMap.
- [Персонажи и предметы](docs/architecture/ragdoll_and_items.md) зависят от порядка тика игры.
  См. `Source/Shared/Weather/Game/VostokSnowShovel.cs` и `Source/Shared/Weather/ShovelMotion.cs`.
  Экипаж находится в `Source/Shared/Vehicles/BOV/Animation/`.
- [Сеть 16p](docs/design/vostok-net16.md) начинается с `Source/Shared/Weather/Game/WeatherNetwork.Hybrid.cs`.
  См. SnowJournal, SnowLink, SnowReconciliation, SnowCheckpoint и `Source/Shared/Core/SnowDatagrams.cs`.
  Сохраняй серверную валидацию, формат пакетов, XML identifier и совместимость сохранений.
- [Шейдеры](docs/architecture/lighting_and_snow.md) лежат в `Shaders/` и `Content/Vehicles/Shaders/`.
  Требуются 13 исходников × DX11 и OpenGL, все 26 бинарников MGFX v8.
  OpenGL использует `vs_3_0` / `ps_3_0`. У snow и vehicle_surface DX11 использует 4_0.
  Сохраняй обе ветви профилей и проверяй заголовки и хеши.

## NATIVE ONLY

Деталь машины создавай в 3D-меше, его узлах, матрицах и `vehicle_surface.fx`.
Для исходного .glb нужен экспорт в формат игры. У bovc4310 на диске только .bovmesh.
До изменения проверь реальные части, pivot, LOD и трансформации.
Абсолютно запрещено дорисовывать детали поверх 3D через SpriteBatch или GUI.
Под запретом линии, окружности, треугольники, прямоугольники, ореолы и градиентные пятна.
Не заменяй ими стропы, стёкла, антенны, фары, дворники, грязь и снег.
Существующий вывод готовой текстуры меша не даёт разрешения рисовать поверх неё.
Новая диагностика допустима только по белому списку внутри `#if SNOW_RD`.
Свет и фары подключай через LightSource, нативный LightMap и skylight.fx.
Проверяй ночное затенение в snow.fx парой кадров с источником и без него.
Сверяй LightMap до композиции, после неё и финальный кадр.

Анимацию оценивай по **конечным мировым координатам костей после Ragdoll.Update**.
Дождись World.Step и UpdateAnimAllAfterPhysicsStep, включая отложенный DoHoldItem.
Измеряй расстояния обеих кистей до рукоятей и пересечение черенка с торсом.
Проверяй худший тик, обе стороны и реплику. Одних внутренних пружин недостаточно.
Не подменяй результат наличием файла, типа, метода или флагом запуска.

Бюджет горячего пути равен 0 B/frame. Пулы создавай до первого рабочего кадра.
Отдельно измеряй первый переход и установившуюся нагрузку.
Запрещены координаты тестовой сцены в продукте и перенос работы за границу замера.
Любое предупреждение компилятора требует устранения причины.

## Client-Instant Feel vs Server State

Все частицы, VFX, звуки, анимации, локальный отклик инструментов, ходьбы, техники и света
обязаны выполняться на клиенте за 0 мс (60 FPS) и никогда не ждать ответа сервера или
сетевых страниц (`SnowJournal`, 12-тиковые батчи). Запрещено блокировать клиентский VFX,
звук, анимации и интерполяцию полётов проверками `if (!WeatherService.Authority)` или
выбросом `Impacts()` для hybrid-клиентов. Серверный авторитет валидирует и тихо
синхронизирует только состояние мира (массу, рельеф, инвентарь, урон, логику дверей/физики)
в MP без ломки клиентской плавности, без скачков на 200 мс батчах и с бюджетом `0 B/frame`.

## No Sterile Passes / Live QA-Breaker

Запрещено принимать геймплейные и визуальные задачи по статичным тестам на плоской крыше.
Любой такой фикс обязан пройти живой динамический гейт на изолированном стенде
(`D:\_AgentArtifacts\runs\baro_isolated`, `0` UI-модалок в кадре):
1. Раскадровка `1:1` (`10 FPS`) в реальном действии игрока (SP + Hybrid MP при сетевом влиянии).
2. Инструментальные замеры: задержка `клик → анимация/частицы/эффект` (мс) и частота частиц (Hz).
3. Проверка на реальных склонах (`ВОСТОК-10` `16.7°–28.3°`) при активном снегопаде/метели.
4. Свип курсора прямо под ноги (`dy ≈ -250 px`): день/ночь, с фонариком и без, палуба/склон/помещение.
5. Автопроверка отсутствия модальных окон UI, закрывающих сцену, + сверка SHA-256/MVID артефактов.

## BLOCKER > WORKAROUND

Если нужен недоступный меш, Blender/Python, текстура или API движка, остановись немедленно.
Верни `BLOCKER` с причиной, проверяемым доказательством и двумя чистыми вариантами.
Для каждого укажи нужный ассет, API или изменение задания.
Не добавляй временный рисунок, заглушку, запасной тест или ослабленный порог.
Честный BLOCKER означает успех. Скрытый обход означает провал.

## Astra → Neon → Astra

1. Astra создаёт [задание по шаблону](docs/architecture/work_order_template.md) в `docs/specs/CURRENT_SPEC.md`.
   До передачи фиксирует базу, точные пути, критерии и воспроизводимый RED.
2. Neon работает строго по этому файлу. Нет задания или разрешения на путь — BLOCKER.
   Исполнителю запрещено менять `tools/SnowVerify/Gates/` и всё дерево `tools/SnowVerify/`.
   Запрещены изменения линтера, сборочных проверок, самого задания и доверенных точек.
   Перед отчётом Neon обязательно запускает `tools/Check-VostokIntegrity.ps1 -Role Builder`.
   Приложи код выхода, логи, SHA, измерения и список непроверенных условий.
3. Astra повторяет тесты независимо, сверяет разрешённые пути и доказательства.
   Builder сравнивает защищённые пути с локальным тегом `checkpoint/harness-v1`.
   Линтер сравнивает код с чистой базой, проверяет индекс и новые файлы.
   Перед приёмкой проверь `git diff --check` и `git status --short`.

## Команды из корня

- Окружение — `$env:GamePath='C:/Steam/steamapps/common/Barotrauma'`
- Сборка — `pwsh -File tools/Build-Vostok.ps1 -Shaders -OutputRoot D:/_AgentArtifacts/runs/vostok_build`
- Целостность — `pwsh -File tools/Check-VostokIntegrity.ps1 -Role Builder`
- Тесты — `dotnet run --project tools/SnowVerify -c Release`
- Сеть — `dotnet run --project tools/SnowVerify -c Release -- --net16`
- Живой стенд — `dotnet run --project tools/SnowVerify -c Release -- --review-sp D:/_AgentArtifacts/runs/baro_isolated/VostokReview/snow-check`

Для живого сценария сначала сверь DLL, XML и шейдеры на изолированной копии.
Стенд расположен в `D:\_AgentArtifacts\runs\baro_isolated`. Не запускай тест в Steam-копии.
Сборка обновляет Windows/ в репозитории. Деплой в LocalMods выполняется отдельно.
Кадры и логи держи в captures/ или D:\_AgentArtifacts. Не коммить кеши и тестовый вывод.
Разделяй в отчёте сборку, офлайн-тест, повтор по архиву и живую проверку.
