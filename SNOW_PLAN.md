# VostokMod Snow Reconstruction Plan

## 1. Сравнение `VostokMod` vs `scpitd-code-side`

| Подсистема | `VostokMod` (текущее) | `scpitd-code-side` (референс) | Решение |
|---|---|---|---|
| Поверхность | `SnowTopology` (4 см цепи) + `SnowField` (3327 LOC, `HBack`/`HTread`, `ContactShadow`, `TreadSignature`, `Granular`) | `SnowTerrain` (10 см) + 2-слойный `SnowCell` + `SnowSubGrid` (2.5 см) + CPU кварт. Bezier `SnowMesh` | **Оставить 4 см цепи + 1D GPU-атлас Vostok** (быстрее CPU Bezier), но **вырезать** `ContactShadow`, `StampImmersion`, `TreadSignature`, `SnowGranularMpm` |
| Контакт стоп | 4-фазный FSM (`FootPhase`), гейт шага 0.56/0.80 м, `wadingCarve` (>30 см), `UpdateSole` -> `Flights` (`SnowContacts.cs`, 1565 LOC) | Прямой 0-ms контакт по AABB/Farseer (`SnowFoot`/`SnowCharacters`), без задержки и stride-блока | **Удалить FSM и `UpdateSole`**; перейти на непрерывный 0-ms контакт с весом опоры `stanceWeight ∈ [0..1]` |
| Коллайдер сугробов | Dual-layer (`ChainShape` + `CoreFix` трапеции), overlap чанков 1.12 м, коллизия голеней/стоп, пинок `LinearVelocity.Y` | Один `ChainShape` + ghost-вершины, in-place обновление, игнор не-стопных конечностей, `SnowTunnelGuard` | **Перенять схему `scpitd`** (один `ChainShape` без overlap/`CoreFix`, ghost-вершины, in-place, без пинка `vel.Y`); добавить фикс-точку `H_bearing` и сглаживание подножия |
| Рендер и перекрытие ног | 2 прохода (`DrawBack` #3 + `DrawFront` префикс), но Pass 1 гейтится `ContactShadow` + `pRimL/R` (±12 см) + `step(-0.25, treadSig)` (`snow.fx`, 782 LOC) | 1 проход в `DrawFront` префиксе (`snow.fx`, 250 LOC), нативный `LightMap`; `sinkRatio=0` (ноги сверху до следа) | **Оставить 2 прохода (`DrawBack` #3 + `DrawFront` префикс до `LightMap` multiply)**, сделать Pass 1 безусловной юбкой по `HFront` + гладкой `frontMask` |
| Частицы контакта | 3 дублирующихся движка: `SnowGranularMpm` (655 LOC) + `SnowFlights` (от подошвы) + `SnowParticles` (854 LOC) | `SnowFlights` + `SnowImpactView` + `SnowWheelEjecta` (пересечение эффектов) | **Удалить `SnowGranularMpm`** и сброс с подошв; Этап 1: контактные частицы **выкл**; Этап 2: единый лёгкий `SnowParticles` |
| MP-синхронизация | `SnowFieldReplication` (285 LOC, блоки по 32 узла, Deflate, 6 Б/узел) | `SnowBlocks`+`SnowSnapshot`+`Cursor` (~1800 LOC custom UDP/Brotli) | **Оставить `SnowFieldReplication`** Vostok (в 6× компактнее), сохранить contact-priority flush |
| Техника и Bloom | Прямые типизированные `WeatherBov` (158 LOC) и `SnowBloomBridge` (32 LOC) | Рефлексия / Expression trees | **Оставить типизированные мосты Vostok** |

---

## 2. Корневые причины дефектов (по фото и коду)

1. **Ботинки рисуются поверх сугроба (`live_drift_000/003/006.png`, `live_macro_01_drift.png`, `live_deck_000.png`):**
   - `Shaders/snow.fx:493-494, 533-538`: `pRimL`/`pRimR` берутся на `±3` узла (`±12 см`), что **уже** следа ботинка (`32–52 см`, `SnowField.cs:1044-1051`), а `min(hLeftRim, hRightRim)` на любом склоне даёт `craterFill = 0` → `hFore ≈ hBack + 1.2 см`.
   - `SnowField.cs:1149-1151, 1298`: `StampFoot` и `PlowShin` срезают `HBack` до `HTread + 3–5 см`, разрушая высоту передней стенки.
   - `SnowContacts.cs:245, 1067, 1077-1082` + `snow.fx:524-528`: Pass 1 гейтится `ContactShadow` (`sole.Y <= bankTopY - 0.008f`); на плоской палубе коллизия стопы с `ChainShape` держит `sole.Y` у `bankTopY` и полностью клипает Pass 1.
2. **Плоская палуба не деформируется или прыгает с задержкой (`live_deck_000.png`, `live_sheet_01_drift.png` ряды 3–4) + «трапеции» (`dx11_run_jump.png`, `dx11_walk_cycle.png`):**
   - `SnowContacts.cs:1092-1191, 1252-1255`: FSM (`FootPhase`) блокирует штамп в `Stance`, гейтит шагом `0.56/0.80 м` (`:1096`), отключает `wadingCarve` при `depth <= 0.30 м` и `slope <= 0.10` (`:1099`).
   - `SnowMaterial.cs:144-147` + `SnowField.cs:1085, 1105-1108, 1236`: при срабатывании `rate=56/s, maxStep=0.28 м` пробивает плоский бокс `w=1` на `2*halfSole` с 5 см фаской, плоским дном `floorPad` и острыми валиками `DepositLateralBerm`.
3. **Завал персонажа назад при сходе с сугроба (`live_sheet_01_drift.png` ряд 2, кадры 7–12):**
   - `SnowContacts.cs:348-372`: берёт **несглаженный** `HBack` из `SampleUnderfoot` (выше slope-clamped `ChainShape`) и при `bearingY - colBottomLocalY > 0.22 м` бьёт `colBody.LinearVelocity.Y = 0.25..1.85 м/с`, подбрасывая капсулу.
   - `SnowContacts.cs:68, 199, 226, 258-261, 558-624`: overlap чанков 1.12 м, вертикальные грани крайних `CoreFix`-трапеций и твёрдые контакты стоп/голеней со склоном.
   - Движок Barotrauma (`Ragdoll.cs:1969-1979`, `HumanoidAnimController.cs:541, 630-637, 656-659, 718-731`): любой drop > `0.1` sim (`10 см`) или подброс сбрасывает `onGround=false`, что **обнуляет `movement`** (дёргает `PullJoint` торса назад) и отключает `FootIK`, пока задняя нога цепляется за склон; вертикальная грань >55° (`|normal.X| > 0.819`) даёт отброс `SteepSlopePushMagnitude = 1.7f`.
4. **Цепочка белых точек (`live_drift_003/006.png`, `live_macro_01_drift.png`) и серые артефакты под техникой (`dx11_vehicles.png`):**
   - 3 источника одновременно спавнят круглые SDF-шарики вдоль хода ноги: `SnowField.StampFoot:1222`/`PlowShin:1336` -> `SnowGranularMpm` (`SnowSurfaceRenderer.cs:514-533`), `SnowContacts.UpdateSole:1378` -> `SnowFlights`, `SnowParticles.ConsumeFieldDepressions:141-315`.
   - Серый столб под колесом/гусеницей в `dx11_vehicles.png`: `SnowField.cs:1548, 1667` задают `ContactShadow = 0.92*w` и `TreadSignature = -0.72*w` (`-1*w`); на краю (`w ≈ 0.25..0.34`) `contactShadow > 0.05`, но `treadSig > -0.25`, и `step(-0.25, treadSig)` (`snow.fx:523`) резко включает полоску Pass 1 поверх шины. Серая дымка — низкоальфовый `mistShadow` (`snow.fx:297-303`).

---

## 3. Архитектура Этапа 1 («Голое ядро»)

*Контактные частицы отключены (`SnowTuning.EnableContactParticles = false`).*

1. **Состояние узла (`SnowField`, 4 см цепи) и атлас (`SnowProfileAtlas`):**
   - Authoritative SoA: `HBack`, `HTread`, `Density`, `ActiveCompaction` (уплотнение верхнего активного слоя `0.35 м`, чтобы оно быстро росло даже на 1.6-м сугробе), `Crust`, `Stain` (`SnowBlood`), `FrontMask` (`[0..1]`) + `PredDeltaBack/Tread`. Удалить `ContactShadow`, `TreadSignature`, `Granular`, `PlowShin`.
   - **Атлас (2 строки на чанк — полная совместимость с `SnowBlood` и Stage 2):**
     - Row `2*r` (4-tap B-spline): `(hBack, hTread, compaction, stain)` — канал крови `Stain` нетронут.
     - Row `2*r + 1` (2-tap linear): `(crust, frontMask, skyExposure, 0)` — единая плавная маска `frontMask ∈ [0..1]` (`0` на открытых дверях/лестницах на Этапе 1; плавно гасится колёсами/гусеницами на Этапе 2 без `step()`-ступенек).
2. **Непрерывный 0-ms контакт стоп без FSM и без «бульдозерной канавы» (`SnowContacts` + `SnowField`):**
   - Каждый физический тик для `LeftFoot`/`RightFoot` читаем фактическую подошву `[heel..toe]`. Вычисляем непрерывный вес опоры:
     - `wSlip = 1 - smoothstep(0.35, 1.35, |footVel.X|)` (с бустом при приземлении `downSpeed > 0.8` или торможении);
     - `wLow = smoothstep(-0.04, 0.03, otherFootY - thisFootY)` (на стоящем персонаже `moveFactor -> 0`, оба ботинка имеют вес `1`);
     - `stanceWeight = clamp(wSlip * lerp(1, wLow, smoothstep(0.15, 0.60, |colliderVx|)), 0, 1)`.
   - **Опорная нога (`stanceWeight`):** плавно вдавливает `HTread` вдоль `[prevSole..curSole]` к `max(MinResidualPad, solePerpH)` экспонентой (`tau = 45 ms`), гладким косинусным ядром (`HalfWidth = 0.13 м`, фаска `0.10 м`, без плоского бокса), валик `<= 0.015 м`, `HBack` опускается лишь на `FootBackDropRatio = 0.25` от проседания `HTread`.
   - **Маховая нога (`1 - stanceWeight`):** только мягко чиркает верхний пух (`SwingGrazeScale = 0.10`, макс. `1.5 см` при `comp < 0.3`), сохраняя чёткие перемычки между шагами.
3. **Гладкий проходимый коллайдер без петли «зыбучих песков» (`SnowBearingProfile` + `SnowContacts`):**
   - **Фиксированная точка опоры:** `H_bearing_raw = min(HTread, HBack - SoftSink(HBack) * (1 - ActiveCompaction))`. Поскольку при сжатии верхнего слоя `ActiveCompaction` быстро достигает `0.55..0.80 >= FootBackDropRatio (0.25)`, выполняется `HBack - SoftSink*(1 - c) >= HTread`, и `min()` фиксируется строго на `HTread == soleY` — бесконечное пробуривание математически невозможно.
   - **Гистерезис и перестройка:** макро-сглаживание `±0.55 м`, `MaxPassableSlope = 0.44` (~23.7° < 30° `SlowlyWalkableSlope` и 55° pushback), ограничение кривизны у подножия сугроба (`MaxToeCurvature`), `ColliderRebuildDeadband = 0.012 м` (вниз `0.015 м`, cooldown `0.12 с` — ноль дрожания под стоящим персонажем).
   - **Геометрия и фильтр:** один `ChainShape` на 8-м чанк без overlap и без `CoreFix`, с ghost-вершинами и in-place обновлением, одиночный флаг `Physics.CollisionWall` (требование `Ragdoll.GetFloorY:1905-1951`). В `PreSolve` при ходьбе с цепью сталкивается **только `anim.Collider`** (стопы/голени не цепляются за склон; рэгдолл/ящики — полностью). Удалить `colBody.LinearVelocity.Y` пинок; оставить crouch-guard (`SnowTunnelGuard`) и гашение stun-импульса от `SupportMarker` в `SnowImpact.Apply`.
4. **Честное 2.5D утопание ботинка (`WeatherClient` + `snow.fx`):**
   - Порядок кадра (`GameScreen.cs:460 -> 462 -> 547 -> 562`): `DrawBack #3` → **Pass 0 (`HBack` + полость `[HTread..HBack]`)** → `DrawCharacters` → `DrawFront` префикс → **Pass 1 (передняя юбка `HFront`)** → `DrawOverWater` двери/лестницы → нативный `LightMap` multiply.
   - **Калибровка перекрытия (`HFront = HTread + (HBack - HTread) * FrontLipRatio`, `FrontLipRatio = 0.78`, `FootBackDropRatio = 0.25`):**
     - Палуба `24 см`: `SoftSink = 0.13 м` → `H_bearing = HTread = 0.11 м`, `HBack = 0.208 м`, `HFront = 0.186 м` → **ботинок утоплен на `7.6–9.5 см`**.
     - Сугроб `1.60 м`: `SoftSink = 0.22 м` → `H_bearing = HTread = 1.38 м`, `HBack = 1.545 м`, `HFront = 1.509 м` → **ботинок/голень утоплены на `12.9–14.5 см`**.
   - **Ограничение юбки и сглаживание краёв:** Pass 1 рисует только верхнюю юбку толщиной `FrontSkirtDepth = 0.26 м` под `HFront` (100% непрозрачна в верхних `0.18 м`, плавно растворяется в Pass 0 на `0.18..0.26 м`), поэтому туловище/голова при приседе, наклоне на склоне или на нижней палубе позади сугроба не перекрываются; открытые двери (`IsGate`) и лестницы (`IsStairs`) плавно гасят `frontMask -> 0` на `±0.25 м` (а `DrawOverWater` рамы/двери рисуются поверх Pass 1). Верхняя кромка `HFront` делит с Pass 0 один world-space шейдинг (Beer-Lambert от `HBack`), `1.5–2.5 px` smoothstep AA и `topEdgeGuard` (без тёмной каймы).

---

## 4. Архитектура Этапа 2 (частицы, техника, свет, полировка)

1. **Частицы пудры (`SnowParticles`, единый клиентский пул):** включить `EnableContactParticles = true`. Эмиссия только от реального сдвига/удара (`|vx| > 1.2 м/с`, приземление, лопата, пробуксовка): мягкие облачка пудры + микро-брызги, без белых шариков и без грязно-серой дымки над шинами.
2. **Техника `WeatherBov`:** сохранить исключение из `ChainShape` и террамеханику `WheeledSnow`; `StampWheel` плавно снижает `FrontMask` (`frontMask = min(frontMask, 1 - vehicleCut * w)`) — открытая колея без вертикальных серых артефактов и без конфликта с каналом `Stain`.
3. **Освещение `LightMap` и полировка:** базовый свет — нативный `LightMap` multiply; опциональные редкие искры наста без RT/SRV hazard; синхронизация `FootstepAudio`, заметание следов, прогон `VostokSnowVerify` + живая игра (SP/MP).

---

## 5. Список файлов и единый тюнинг

- **Удалить:** `Source/Shared/Weather/Snow/SnowGranularMpm.cs`.
- **Создать (Этап 1):** `Source/Shared/Weather/Snow/SnowTuning.cs`.
- **Изменить (Этап 1):** `SnowField.cs`, `SnowContacts.cs`, `SnowBearingProfile.cs`, `SnowMaterial.cs`, `SnowImpact.cs`, `SnowRuntime.cs`, `SnowProfileAtlas.cs`, `SnowSurfaceRenderer.cs`, `WeatherClient.cs`, `Shaders/snow.fx`.
- **Изменить (Этап 2):** `SnowParticles.cs`, `WeatherBov.cs`, `SnowField.cs` (`StampWheel`/`FrontMask`), `Shaders/snow.fx`.

```csharp
// Source/Shared/Weather/Snow/SnowTuning.cs
public static class SnowTuning {
    public static bool EnableContactParticles = false; // Этап 1 = false, Этап 2 = true
    // Опора, фикс-точка и проходимость (SnowBearingProfile + SnowContacts)
    public static float BearingSmoothRadius = 0.55f, MaxPassableSlope = 0.44f, MaxToeCurvature = 0.90f;
    public static float SoftSinkMinDepth = 0.05f, SoftSinkShallow = 0.13f, SoftSinkDeep = 0.22f, SoftSinkMaxFrac = 0.54f;
    public static float ColliderChunkWidth = 8.0f, ColliderDeadbandUp = 0.012f, ColliderDeadbandDown = 0.015f, ColliderCooldown = 0.12f;
    // Непрерывный 0-ms контакт стоп без FSM (SnowContacts + SnowField)
    public static float StanceSlipLow = 0.35f, StanceSlipHigh = 1.35f, SwingGrazeScale = 0.10f;
    public static float FootKernelHalfWidth = 0.13f, FootBevelWidth = 0.10f, FootCompactTau = 0.045f;
    public static float FootBackDropRatio = 0.25f, FootRimMaxHeight = 0.015f, MinResidualPad = 0.035f, ActiveLayerDepth = 0.35f;
    // Визуальная юбка Pass 1 (snow.fx + SnowProfileAtlas)
    public static float FrontLipRatio = 0.78f, FrontSkirtOpaque = 0.18f, FrontSkirtFadeEnd = 0.26f, GateFadeRadius = 0.25f;
    // Этап 2: частицы и техника
    public static float ParticleMinSpeed = 1.2f, VehicleFrontCutBlend = 1.0f;
}
```
