# LIVE_QA_OVERHAUL_SPEC · Единый контракт живого ремонта (Срезы А, Б, В)

База: `master@7487c0c`, Barotrauma `1.15.38.1`, карта `ВОСТОК-10`. Объединяет аудит `live-qa-audit.md`, план `live-qa-plan.md` и все требования `docs/specs/LIGHTING_ARCHITECTURE_SPEC.md` (`B1..B9`) в 3 последовательных вертикальных среза.

**Общие инварианты всех срезов:** `NATIVE ONLY` (0 2D-оверлеев), `Client-Instant Feel vs Server State` (0 мс клиентский VFX/отклик), `No Sterile Passes / Live QA-Breaker` (0 UI-модалок, сырая `1:1` раскадровка, SHA-256 + MVID), `0 B/frame` GC в горячем пути, `0` предупреждений компилятора, `26/26` MGFX v8 DX11 + OpenGL `ps_3_0`, `TruckRender Max < 2.5 мс`, сохранение форматов пакетов/XML/сохранений, `Check-VostokIntegrity.ps1 -Role Builder` GREEN, `VostokSnowVerify` (`93/93`), `--net16`, `SnowPersistence.ps1` (`24/24`), `Night.ps1` GREEN.

---

## 1. Срез А — Лопата, 60 FPS частицы и мгновенный клиентский отклик (0 мс)

- **Непрерывное копание и 0 мс отклик (`VostokSnowShovel.cs`, `ShovelMotion.cs`):** убрать блокировку `shootHeld` при удержании ЛКМ (авто-перезапуск `Dig` после `Finish()` пока ЛКМ зажата и есть место в ковше; `Throw` — по ЛКМ+ПКМ). Сократить лаг врезания (`ShovelMotion.Entry` и длительность `Dig`/`Throw`). Включить локальный клиентский старт цикла, позы и предсказанный VFX для `Character.Controlled` в SP и Hybrid MP без ожидания сервера (`WriteCompactNet`/`ReadCompactNet` тихо сверяют массу ковша без сброса активного цикла).
- **Мгновенные контактные частицы (`SnowField.Blade.cs`, `VostokSnowShovel.cs`, `SnowFlights.cs`, `SnowParticles.cs`):** вызывать `EmitDepression` из `SnowField.CutBlade` при каждом реальном снятии снега (как в `SnowField.cs:2236`), исключив задержку до `sample % 5 == 0` и слияние `< 0.15 m`. В `WeatherNetwork.cs:63` убрать пропуск `peer.Hybrid` в `Impacts()` (или маршрутизировать удалённые брызги с дедупликацией локального предсказания) — 0% потерь `EmitSpray` в Hybrid MP.
- **60 FPS полёты без 200 мс заморозок (`WeatherService.cs:155-160`, `SnowCheckpoint.cs:240`, `WeatherNetwork.Hybrid.cs:414-455`):** включить `Flights.StepClient` на каждом тике при `WeatherNetwork.LiveSnow == true`; при `Adopt` плавно согласовывать активные слоты полётов вместо жёсткого `RestorePage(0, ...)` на 12-тиковых (200 мс) шагах `SnowJournal`.
- **Снятие лишних `!WeatherService.Authority` с клиентского VFX/анимаций:** `SnowContacts.cs:590,931,1101-1124` (локальное предсказание шагов/брызг видимых персонажей и визуального отклика динамических предметов), `WeatherBov.cs:101,148` + `WheeledDynamics.cs:310` (клиентский VFX отрыва комьев/колёсного снега без ожидания телеметрии), `WeatherGameplay.cs:27,43` + `WeatherBlood.cs:15` (локальный визуальный отклик капель крови и удара заклинившей двери; авторитет массы/рельефа/физики/дверей остаётся на сервере).
- **Non-goals (Срез А):** не менять `SnowJournal.Interval`, формат сетевых пакетов, физику склонов/метели, шейдеры, свет, `BathModule.cs`/`ThermalRuntime.cs`.

## 2. Срез Б — Честная физика и рендер снега на склонах (`16.7°–28.3°`)

- **Защита вырезов от обрушения `Yield` (`SnowField.Section.cs:66-265`, `SnowField.cs:1468-1708,2779-2787,3819-3854`):** в `YieldPair`/`YieldSection`, `RelaxLocalSlope` и `StepReposeSlumping` учитывать уклон подложки (`nd.Slope`) и сцепление материала (`Crust`, `ActiveCompaction`, `Density`) вместо сравнения абсолютного `GroundY + H*InvNormalY` против фиксированного `0.45*dx` — вырез лопатой и шаг на склоне `16.7°–28.3°` дают `Yield < 0.25 * Shovel` без лавинного выпрямления.
- **Честная метель и сохранность корки (`SnowField.cs:3312-3371,3526-3596`):** в `ApplySnowfall` убрать агрессивное обнуление `Crust -= addH * 4.5f` до `0.02` (плавное экспоненциальное ослабление поверхностной корки без уничтожения несущего слоя). В `CaptureWindblownSnow` (`WindRefill`) и `Saltation` откалибровать перенос и занос впадин на склонах с учётом `Crust`/`ActiveCompaction`, чтобы 60 с метели сохраняли `>= 55%` глубины следа/выреза (вместо `-88%`).
- **Чёткая рельефная кромка без «желе»-размытия (`Shaders/snow.fx:536-579`, `SnowChainMesh.cs:177`, `SnowProfileAtlas.cs:217-218`):** заменить 4-tap Uniform Cubic B-Spline `(p0+4*p1+p2)/6` на адаптивную монотонную интерполяцию по тем же 4 сэмплам `p0..p3` (clamped в `[min(p1,p2), max(p1,p2)]`, 0 overshoot, 0 лишних `tex2D`, в лимите OpenGL `ps_3_0`). В `SnowChainMesh.cs` ограничить усреднение `vSlope` на резких переломах склона без разрывов стыков; в `SnowProfileAtlas.cs` согласовать `DisplayHeight * invNy` с `ChainCoverPS`.
- **Non-goals (Срез Б):** не менять лопату/сеть/частицы (Срез А), свет/`skylight.fx` (Срез В), сохранение массы и `SnowPersistence.ps1`.

## 3. Срез В — Единая физическая архитектура освещения (`LIGHTING_ARCHITECTURE_SPEC`, `B1..B9`)

- **Единое пространство координат (`B2`, `B6`):** `WeatherClient.Covering()` через `Matrix.Invert(WeatherMap.DrawTransform(cam.Transform))` по 4 углам вьюпорта; `WeatherLight.LightTransform(cam, map)` = `WeatherMap.DrawTransform(cam.Transform) * CreateScale(LightMapScale, LightMapScale, 1f)` (1:1 с `LightManager.cs:257`); 4-угольный AABB `ZoneClip` при `cam.Rotation != 0`.
- **Масштабно-инвариантный в метрах транспорт (`B1`, `B8`):** в `SkyProjection.cs` + `SkyLightRenderer.cs` — расписание шагов WB-MRP GI в метрах `{0.25, 0.50, 1.0, 2.0, 3.0, 1.0, 0.25} m` (`strideUv = max(1/giSize, strideM / SdfWorldRect.zw)`), исключая обвал GI при `zoom 1.05→1.30` и сдвиге курсора `dy ≈ -250 px`; в `TraceExteriorSky` — `t0 = 0.14 m`, шаг `[0.10..2.1] m`, предел `24 m`; в `DiscResolvePS` — `kernelM = 0.085 m`; в `SdfWallVS` — раздутие тонких стен `<= min(SdfTexel.z * 0.65, 0.14 m)` (паритет `High↔Low`).
- **Глобальная верхняя окклюзия и `belowStation = 0` (`B2`, `B4`, `B6`):** в `SkyShadowMesh.cs` + `SkyLightRenderer.cs` — 6-конусная проекция верхней полусферы (`ShadowVS` + `mesh.DrawShadowEdges()`, `ShadowReach = mesh.Reach`, пересчёт по `sdfDirty`) против ложного `exited=1 → 100% sky` на `-26 m`. В `Shaders/skylight.fx` (`ResolveCombinePS`) строго `added = 0` при `zone.y <= 0` / ниже горизонта `skylineY`, единая `wallMask` (0 шва `1 px` на `zone.y == 0`), вычитание двойного `VanillaAmbient` вне `Hull`. В `Shaders/sky.fx` — зажать подгоризонт `el < 0` к тёмному грунту (0 утечки в `LosMode.Transparent`).
- **Окклюзия `flatDeck` с защитой `Gap` и потолочных ламп (`B3`):** в `WeatherMap.WallGeometry` непрозрачные перекрытия (`wall.HasBody && !wall.IsPlatform && wall.StairDirection == Direction.None`, не catwalk/grate/ladder, включая `flatDeck` с `CastShadow=false`) передают `castsShadow: true` в `grid.PaintConvex` и на `#if CLIENT` регистрируют нативный `Barotrauma.Lights.ConvexHull` (освобождается при сбросе раунда). **Обязательная защита:** вырезать/не перекрывать проёмы `Gap` (люки/двери) и не душить потолочные/встроенные лампы (`LightComponent` внутри или вплотную к телу перекрытия), сохраняя 0 пробоя фонарика сквозь сплошную палубу (`~600 px → 0 px`).
- **SDF-затенённый отскок фонарика в твёрдый пол (`B4`):** сохранить отключение 512 px нетеневого `DrawHalo` (`VanillaWorldHighlights.cs`), но в `WeatherLightHalos.cs` + `SkyLightRenderer.cs` (`LocalLightPS`) при близком попадании направленного `LightSource` игрока в твёрдый пол/склон (`<= 1.2 m`) добавлять SDF-затенённый отражённый отскок (`radius <= 1.6 m`, строго `* (1 - wallMask)` и `TraceLocalSoft`) — убирает 65–85% чёрный провал при курсоре вниз без утечек сквозь пол/стены и без 2D-оверлеев.
- **`snow.fx`, `weather.fx`, `SnowSurfaceRenderer.cs` и `VehicleMeshLighting.cs` (`B5`, `B7`, `B9`):** в `SnowSurfaceRenderer.cs:435` передавать `1f/lightMap.Width, 1f/lightMap.Height` в `LightMapParams.xy`. В `Shaders/snow.fx` (выполняется после Среза Б): согласовать `fromSky` с `HdrShoulder`, исключить интерьерный GI из детектора `lamp`, убрать нефизический пол `0.28`, подключить `LightMapTex` в `AirPowderPS`/`AirClodsPS`/`Powder`, устранить `NaN` (`rsqrt(max(dot(n,n), 1e-5))` в `AirPowderPS:295`), вынести аналитический `aa` и все `tex2D`/`tex2Dlod` до `clip()`/дивергентных веток (`OpenGL ps_3_0`). В `Shaders/weather.fx:176,295-296` убрать пол `LightScreen.w * 0.84` и модулировать `fogInc` по `LightMap`. В `VehicleMeshLighting.cs:1098` исправить знак X луны на `-MathF.Sin(solar.MoonAzimuth) * MathF.Cos(solar.MoonAltitude)`.

## 4. Единственные разрешённые пути для билдера

Исходники C# (Срезы А, Б, В) и 4 исходных шейдера:
```text
Source/Shared/Weather/Game/VostokSnowShovel.cs
Source/Shared/Weather/ShovelMotion.cs
Source/Shared/Weather/Snow/SnowField.Blade.cs
Source/Shared/Weather/SnowFlights.cs
Source/Shared/Weather/Snow/SnowCheckpoint.cs
Source/Shared/Weather/Game/WeatherNetwork.cs
Source/Shared/Weather/Game/WeatherNetwork.Hybrid.cs
Source/Shared/Weather/Game/WeatherService.cs
Source/Client/Weather/SnowParticles.cs
Source/Shared/Weather/Snow/SnowContacts.cs
Source/Shared/Weather/Game/WeatherBov.cs
Source/Shared/Vehicles/BOV/Physics/WheeledDynamics.cs
Source/Shared/Weather/Game/WeatherGameplay.cs
Source/Shared/Weather/Game/WeatherBlood.cs
Source/Shared/Weather/Snow/SnowField.Section.cs
Source/Shared/Weather/Snow/SnowField.cs
Source/Client/Weather/SnowChainMesh.cs
Source/Client/Weather/SnowProfileAtlas.cs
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
Shaders/snow.fx
Shaders/skylight.fx
Shaders/weather.fx
Shaders/sky.fx
```

Производные бинарники только от `tools/Build-Vostok.ps1 -Shaders`:
```text
Shaders/snow_dx11.mgfxo
Shaders/snow_opengl.mgfxo
Shaders/skylight_dx11.mgfxo
Shaders/skylight_opengl.mgfxo
Shaders/weather_dx11.mgfxo
Shaders/weather_opengl.mgfxo
Shaders/sky_dx11.mgfxo
Shaders/sky_opengl.mgfxo
Windows/Client/VostokModClient.dll
Windows/Server/VostokModServer.dll
```

**Запреты для билдера:** правки `tools/SnowVerify/**`, `tools/Check-VostokIntegrity.ps1`, `tools/Build-Vostok.ps1`, `AGENTS.md`, `docs/specs/**`, `Content/**`, XML-схем, файлов в `$env:GamePath`, 2D-оверлеи, координаты стенда в коде, аллокации в кадре.

## 5. Гейты приёмки (RED → GREEN)

- **Срез А:** `pwsh -NoProfile -File tools/SnowVerify/Gates/ShovelFeel.ps1 -OutDir <run>` (`>= 4` циклов за 5 с удержания ЛКМ, `click→stroke <= 33 ms`, `click→particles <= 50 ms`, частицы `>= 10 Hz`, плавность `Flights` 60 FPS в SP + Hybrid MP, `shovel_feel_10fps_1to1.png`).
- **Срез Б:** `pwsh -NoProfile -File tools/SnowVerify/Gates/SlopeSnow.ps1 -OutDir <run>` (`ВОСТОК-10` `chain=50` `16.7°–28.3°`, `Yield < 0.25 * Shovel`, сохранение `>= 55%` глубины за 60 с метели, `Crust` не падает до `0.02`, чёткая кромка выреза, `0` обрывов геометрии, `slope_snow_1to1.png`).
- **Срез В:** `pwsh -NoProfile -File tools/SnowVerify/Gates/LightingAudit.ps1 -OutDir <run>` + `Night.ps1` (`0` утечки `belowStation`/палубы/`-26m`, `0` шва `1 px`, паритет `zoom 1.05↔1.30` и `High↔Low`, без провала в чёрный при курсоре вниз).
- **Обязательные регрессии и чистота:** `SnowPersistence.ps1` (`24/24`), `VostokSnowVerify` (`93/93`), `--net16`, `Check-VostokIntegrity.ps1 -Role Builder` GREEN, `0` UI-модалок, `0` invalid fixtures, сверка SHA-256 + MVID.
