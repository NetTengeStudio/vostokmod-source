# LIGHTING_ARCHITECTURE_SPEC · Физически согласованная архитектура освещения

База: `master@7487c0c`, Barotrauma `1.15.38.1`. Контракт закрывает все корневые причины `B1..B9` из `lighting-forensics.md` единым физическим пайплайном без экранных костылей и 2D-оверлеев.

## 1. Единое пространство координат и масштабно-инвариантный транспорт (`B1`, `B2`, `B3`, `B6`, `B8`)

### 1.1 Точная согласованность матриц `Camera` ↔ `LightManager` ↔ `SkyLightRenderer` (`B6`)
- **`WeatherClient.Covering()`:** вычислять видимый прямоугольник станции напрямую через `Matrix.Invert(WeatherMap.DrawTransform(cam.Transform))` по 4 углам вьюпорта вместо `Camera.WorldView` (чей `Width/Height` отстаёт на неинтерполированном `Zoom`, `Camera.cs:93-100,220-224`).
- **`WeatherLight.LightTransform(cam, map)`:** использовать `WeatherMap.DrawTransform(cam.Transform) * Matrix.CreateScale(LightMapScale, LightMapScale, 1f)` (точное совпадение со `spriteBatchTransform` в `LightManager.cs:257`) при нецелых `W*Scale` и `LightMapScale = 0.5 / 1.0`.
- **`ZoneClip` при повороте (`B2`):** строить AABB `ZoneClip` по всем **4** трансформированным углам `grid.Bounds` (не только `p0, p1`), чтобы `cam.Rotation != 0` не отсекал зону.

### 1.2 Масштабно-инвариантный в мировых метрах GI / Sky / DiscResolve (`B1`, `B8`)
- `SkyProjection` сохраняет двоичный шаг `Pitch` для стабильной привязки текселей при панораме, но **все дистанции переноса, шаги и ядра фильтра задаются в мировых метрах**, а не в текселях:
  - **WB-MRP GI (`RenderWbMrpGi`):** единое расписание физических шагов в метрах `{0.25, 0.50, 1.0, 2.0, 3.0, 1.0, 0.25} m` (`strideUv = max(1/giSize, strideM / SdfWorldRect.zw)`). Итог: идентичная дальность (~8 м) и затухание GI при переключении `Pitch` (`0.125↔0.0625m` на `zoom 1.05↔1.30`, сдвиг курсора под ноги) и `High↔Low`.
  - **Диффузное небо (`TraceExteriorSky`):** фиксированный шаг старта `t0 = 0.14 m`, кламп шага `[0.10..2.1] m` и предел трассировки `24 m` независимо от `SdfTexel.z`.
  - **Консервативность `High↔Low` (`B8`):** в `DiscResolvePS` радиус фильтра задаётся в метрах (`kernelM = 0.085 m`, `d = min(1.5 * LightTexel.xy, kernelM / SdfWorldRect.zw)`), а в `SdfWallVS` раздутие тонких стен ограничено `min(SdfTexel.z * 0.65, 0.14 m)` (исключает раздутие стен до `0.59 m` и 3× размытие проёмов на Low).

### 1.3 Глобальная верхняя окклюзия и границы `inZone == 0` (`B2`)
- **Устранение ложного `exited=1 → 100% sky`:** заменить/ограничить выход луча `TraceExteriorSky` за верх `SdfWorldRect` глобальной геометрической проекцией 6 верхних полусферных конусов (`dirs[6]`) через существующий `ShadowVS` + `mesh.DrawShadowEdges()` по всей длине станции (`ShadowReach = mesh.Reach`, пересчёт только при `sdfDirty`, 0 затрат на кадр камеры). На `-26 m` под палубой или под навесами верхние перекрытия выше окна SDF дают точное `0` пропускание неба.
- **Безопасная ветка `inZone == 0`:** запрещено заливать `(Ambient+Sun+Moon)` без `wallMask` ниже `zone.Bottom` или при `zone.y <= 0` / ниже линии горизонта `skylineY`. Под станцией и за её боковыми границами ниже поверхности — строго `added = 0`.

### 1.4 Согласованная окклюзия палуб `CastShadow=false` (`B3`)
- В `WeatherMap.WallGeometry`: непрозрачные перекрытия (`wall.HasBody && !wall.IsPlatform && wall.StairDirection == Direction.None`, не grate/catwalk/ladder), прилегающие к `Hull` сверху (включая `flatDeck` с `CastShadow=false`), обязаны передавать `castsShadow: true` в `grid.PaintConvex` (попадают в `LightGeometry`, `MaterialRT`, `sdfMask`, `ProjectDisc`, `GiPropagate`).
- На клиенте (`#if CLIENT`) для таких перекрытий регистрировать соответствующие `ConvexHull` (`Barotrauma.Lights.ConvexHull`, освобождаемые при сбросе раунда) — гарантирует единую геометрию теней для ванильного `LightSource` (фонарик, фаеры, фары) и `SkyLightRenderer` без пробоя сквозь палубу.

## 2. Физически корректный композитинг, LOS, `snow.fx` и `weather.fx` (`B4`, `B5`, `B6`, `B7`, `B9`)

- **Без двойного `AmbientLight` (`B6`):** в `ResolveCombinePS` вычитать базовую заливку `LightManager.AmbientLight` вне `Hull` (`lamp = max(0, lampSample.rgb - VanillaAmbient * (1 - roomMask) * (1 - wallMask))`) до сложения `lamp + added` и `HdrShoulder`.
- **Изоляция `DrawSky` от `LosEffect` (`B4`):** в `sky.fx` для `el < 0` исключить усиление `skyUp * 0.86` через `UnlitRgb` (зажимать подгоризонт к тёмному грунту); ограничить утечку фона в `LosMode.Transparent` (`GameScreen.cs:595-630`).
- **Прицеливание фонариком вертикально вниз в твёрдый пол (`B4`):** сохранить отключение 512px нетеневого `DrawHalo` в `VanillaWorldHighlights`, но при близком попадании активного направленного `LightSource` персонажа в твёрдую поверхность (`<= 1.2 m`) добавлять в `WeatherLightHalos`/`LocalLightPS` SDF-затенённый локальный отражённый отскок (`radius <= 1.6 m`, строго `* (1 - wallMask)` и трассировка `TraceLocalSoft`) — исключает схлопывание кадра в чёрный без утечек в стены и за LOS.
- **Чистый `snow.fx` и `SnowSurfaceRenderer` (`B5`, `B7`):**
  - В `SnowSurfaceRenderer.cs:435` передавать `1f / lightMap.Width, 1f / lightMap.Height` в `LightMapParams.xy` (верно при `LightMapScale = 0.5 / 1.0`).
  - В `ReadSnowLighting` приводить `fromSky` к той же шкале `HdrShoulder`, что и `LightMapTex`, и исключать вклад интерьерного GI из детектора `lamp`, чтобы фонарик днём не обнулялся (`centre - fromSky < 0`), а тень в комнате не имитировала лампу. Убрать нефизический минимум `0.28` на кромке (`snow.fx:750-751`) при `contrast == 0`.
  - Подключить чтение `LightMapTex` в `AirPowderPS`/`AirClodsPS`/`Powder` (`snow.fx:158-395`) для честного затенения и реакции на фонарик.
  - Устранить `NaN` в `AirPowderPS` (`snow.fx:295`: `rsqrt(max(dot(n, n), 1e-5))` вместо `normalize` в `(0,-0.42)`). В `ChainCoverPS` вынести аналитический `aa` (без `fwidth` после `clip()` и ветки `dEave < R`) и все выборки текстур (`tex2D`/`tex2Dlod`) до `clip()` и дивергентных веток (`ps_3_0`).
- **Атмосфера и знак луны (`B9`):** в `weather.fx:176,295-296` убрать пол `LightScreen.w * 0.84` в `ParticlePS` и модулировать `fogInc` локальной освещённостью `LightMap` (0 свечения снежинок и дымки в полной тени). В `VehicleMeshLighting.cs:1098` исправить знак X луны на `-MathF.Sin(solar.MoonAzimuth) * MathF.Cos(solar.MoonAltitude)` (совпадение с `WeatherLighting.cs:99`).

## 3. Инварианты и вертикальные срезы реализации

- **Инварианты:** `NATIVE ONLY` (0 2D-оверлеев), `0 B/frame` GC (`SnowTick`, `SnowDraw`, `Contacts`, переходы `LightOverhaulTests`), `26/26 MGFX v8` (DX11 + OpenGL `ps_3_0` в лимите инструкций, 0 предупреждений), `TruckRender Max < 2.5 мс`, 0 регрессий `SnowPersistence.ps1` (24/24), `VostokSnowVerify` (93/93), `--net16`, совместимость с `Night.ps1`.
- **Срез 1 — Пространство координат, глобальное небо и окклюзия палуб (`B1`, `B2`, `B3`, `B6`, `B8`):** `SkyProjection.cs`, `SkyLightRenderer.cs`, `SkyShadowMesh.cs`, `WeatherLight.cs`, `WeatherClient.cs`, `WeatherMap.cs`, `Shaders/skylight.fx`. Приёмка: 0 пробоя сквозь `flatDeck`, 0 скачка GI при `zoom 1.05↔1.30` и сдвиге курсора, 0 засвета на `-26m`, паритет `High↔Low`.
- **Срез 2 — Композитинг, `LOS`, отскок фонарика в пол и `sky.fx` (`B4`, `B6`):** `WeatherLight.cs`, `WeatherLightHalos.cs`, `WeatherPainter.cs`, `VanillaWorldHighlights.cs`, `Shaders/skylight.fx`, `Shaders/sky.fx`. Приёмка: 0 двойного `AmbientLight`, 0 утечки `DrawSky` в `LOS`, отсутствие провала в чёрный при прицеливании в твёрдый пол.
- **Срез 3 — `snow.fx`, `weather.fx` и `VehicleMeshLighting` (`B5`, `B7`, `B9`):** `SnowSurfaceRenderer.cs`, `Shaders/snow.fx`, `Shaders/weather.fx`, `VehicleMeshLighting.cs`. Приёмка: 0 `NaN`, чистый OpenGL `ps_3_0`, точный `LightMapParams.xy`, честный отклик снега на фонарик вниз, `LightingAudit.ps1` GREEN (`0 failed, 0 invalid fixtures`), `VostokSnowVerify` 93/93, `SnowPersistence.ps1` 24/24, `Check-VostokIntegrity.ps1 -Role Builder` GREEN.

## 4. Единственные разрешённые пути для билдера

Существующие исходники и шейдеры (при передаче билдеру Astra фиксирует базу и обновляет `$specPath`/readonly в `Check-VostokIntegrity.ps1`):
```text
Source/Client/Weather/SkyProjection.cs
Source/Client/Weather/SkyLightRenderer.cs
Source/Client/Weather/SkyShadowMesh.cs
Source/Client/Weather/WeatherLight.cs
Source/Client/Weather/WeatherLightHalos.cs
Source/Client/Weather/WeatherClient.cs
Source/Client/Weather/WeatherPainter.cs
Source/Client/Weather/SnowSurfaceRenderer.cs
Source/Client/Core/VanillaWorldHighlights.cs
Source/Client/Vehicles/BOV/Presentation/VehicleMeshLighting.cs
Source/Shared/Weather/Game/WeatherMap.cs
Shaders/skylight.fx
Shaders/snow.fx
Shaders/weather.fx
Shaders/sky.fx
```

Производные бинарники только от `tools/Build-Vostok.ps1 -Shaders`:
```text
Shaders/skylight_dx11.mgfxo
Shaders/skylight_opengl.mgfxo
Shaders/snow_dx11.mgfxo
Shaders/snow_opengl.mgfxo
Shaders/weather_dx11.mgfxo
Shaders/weather_opengl.mgfxo
Shaders/sky_dx11.mgfxo
Shaders/sky_opengl.mgfxo
Windows/Client/VostokModClient.dll
Windows/Server/VostokModServer.dll
```

**Запреты:** правки `tools/SnowVerify/**`, `tools/Check-VostokIntegrity.ps1`, `tools/Build-Vostok.ps1`, `AGENTS.md`, `Content/**`, XML-схем, `C:\Steam\steamapps\common\Barotrauma`, 2D-оверлеи, координаты стенда в коде, аллокации в кадре.

## 5. Гейт приёмки (RED → GREEN)
- Команда: `pwsh -NoProfile -File tools/SnowVerify/Gates/LightingAudit.ps1 -OutDir <run>` (плюс `Night.ps1`, `SnowPersistence.ps1`, `VostokSnowVerify`, `--net16`, `Check-VostokIntegrity.ps1 -Role Builder`).
- Обязательны `0` invalid fixtures, `0` UI-модалок в кадре, сверка SHA-256 + MVID, `1:1` сырые кадры, киноленты и diff/leak-карты.
