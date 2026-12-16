# SNOW_PERSISTENCE_SPEC · Системная устойчивость и физика снега

База: `master@b0acec2` (`checkpoint/lighting-v1`), Barotrauma `1.15.38.1`. Контракт закрывает все подтверждённые корневые причины из `snow-forensics.md` без костылей.

## 1. Целевая единая архитектура состояния снега

### 1.1 Структуры данных и жизненный цикл (SP и MP)
- **Авторитетное пластическое состояние `SnowField`:** `HBack`, `HTread`, `PowderMass`, `CompactedMass`, `Density`, `ActiveCompaction`, `Crust`, `MeltFilm`, `Stain`, `HFront`, `FrontMask`, `pressedTread`, `vehicleFrontCut`, `SnowFlights`.
- **SP (`Authority=true`):** контакты, лопата, погода и гравитация мутируют `SnowField` напрямую; `DisplayHeight == VisualBack/VisualTread == HBack/HTread`.
- **MP:** сервер — единственный источник истины, фиксирует все внешние операции и переходы погоды в детерминированный `SnowJournal` (12-тиковые страницы, `Dt=1/60s`). Клиент ведёт `replica.Confirmed` строго через `SnowJournal.Replay` и накладывает поверх него **тик-привязанный, ограниченный слой локального предсказания** (`PredDeltaBack/Tread`, `predTick`, `predictionHold`, `predActive/activePredNodes`).
- **Перенос состояния (`TransferFrom`):** при пересборке карты с тем же `LayoutHash` сохранять `vehicleFrontCut`, `FrontMask`, `pendingSnowfall` и `pendingRefill`.

### 1.2 Инвариант сохранения массы
- В сухой системе без погоды `TotalMass + Flights.Mass + Flights.Exported + CarriedPayloads == const` (`|dM| < 1e-6 kg` на операцию, `0.000 kg` через люки).
- Перед изъятием вытесняемой массы в `StampBody`, `StampWheel`, `StampBelly` проверять реальную ёмкость приёмников (`FootRimCapacity` / ёмкость носового вала) с учётом `LockedWall`, `Supported`, `nodeHardCap`. Непоместившийся остаток не уничтожать: ограничивать изъятие или возвращать в источник/подбор (`DepositBowWave`/`DepositLateralBerm` обязаны возвращать неразмещённый остаток).

### 1.3 Разделение слоёв: Пластика vs Погода vs Реконсиляция vs Аудио
- **Пластическое состояние (`SnowField`, `Section`, `Tyres`, `Blade`):**
  - `YieldSection`/`YieldPair`: уважать `LockedWall` (`pressedTread`) и `Crust`/сцепление (не размывать стенки следов, колей и срезов лопаты ниже физического угла откоса); в `YieldPair` переносить вместе с массой и `ActiveCompaction`, `Crust`, `MeltFilm`.
  - `StepReposeSlumping`: убрать обрушение свободного откоса до `0.06*dx` (2.4 мм/ячейку), засыпающее срез лопаты за 15 тиков; ослабление откоса при `ch.HasGates` ограничить локальной зоной у люка, а не всей цепью.
  - `CommitTransfers`: убрать удвоение подъёма `HTread` (`close=min(0.5*gap,|h|)` -> `+2*h`), чтобы перенос массы консервативно менял `HBack`/`HTread` без 2× закрытия полостей.
  - `RollTyre`/`StampWheel`: выставлять `pressedTread=true` на уплотнённой колее наравне со следами ног.
- **Физические источники и стоки погоды (`SnowField.cs`):**
  - `CaptureWindblownSnow`: убрать 22.5× усиление (`fallRate/SnowFallSpeed * wind * drifting`); скорость заноса полости ограничить реальным потоком сальтации и долей выпадения (не выше ~3× фонового снегопада в метель), сохраняя уплотнённую подложку (`CompactedMass`, затухание `ActiveCompaction` пропорционально доле свежего слоя, не `-4.5*fill`).
  - `ApplySnowfall`: убрать выборочное заравнивание ям об `nodeNaturalCap` (при `HBack >= nodeNaturalCap` фон не должен «замораживаться», пока ямы затягиваются до `0.58 m`; прирост осадков равномерен по экспозиции до `nodeHardCap` с честным ветровым выдуванием).
  - Сальтация (`StepWeather`): убрать форсированный захват `+0.55` + 2× подъём `HTread` в полость.
- **Авторитетная реконсиляция (`SnowCheckpoint`, `SnowReconciliation`, `SnowJournal`, `WeatherService`, `WeatherNetwork.Hybrid`, `SnowRuntime`):**
  - Выставлять `predictionHold` и клиентский тик на ВСЕХ локальных писателях предсказания (`StampFootContinuous`, `SweepFootCarry`, `RollTyre`, `StampWheel`, `StampBelly`, `StampProne`, `StampBody`, `RelaxLocalSlope`).
  - В `Adopt()` запрещено слепо обнулять `PredDeltaBack/Tread` и бросать `predActive/activePredNodes`: выполнять тик-привязанный rebase (`RebasePrediction`: вычитать подтверждённый сервером сдвиг из `PredDelta`), сохраняя неподтверждённый локальный след в пределах `predictionHold` без отката за 150 ms.
  - Отключить расходящийся клиентский `StepWeather`/`StepGravity` поверх живого поля в `WeatherService.SimulateSnow` (подтверждённое состояние движется строго через `SnowJournal.Replay`).
  - Детерминированно журналировать погодные команды/ветер/пробуждения в `SnowJournal`, чтобы `FIX`-дрейф в MP равнялся `0`.
  - В `SnowJournal.Capture` передавать фактическую глубину деформации (а не хардкод `0.035/0.06/0.21 m`) в `SnowImpulse` (`HOT`).
- **Бюджет `0 B/frame` (`Contacts` / `SnowAudio`):**
  - Вывести вызов `FootstepAudio.Play`/`SoundCue.PlayOnce` (аллокация ванильного `SoundChannel` ~28 Б/тик) из `SnowContacts.StepAll` / `FrameCosts.Contacts` через предварительно выделенный кольцевой буфер value-type событий шага, воспроизводимый в `WeatherClient.Step` вне `FrameCosts.Snow` и `FrameCosts.Contacts`.

## 2. Диагностический трассировщик мутаций ячеек (`#if SNOW_RD`)
- Строго под `#if SNOW_RD` (0 байт памяти, 0 полей и 0 инструкций в Release `SnowRD=0`).
- Кольцевой буфер фиксированных структур `{ uint Tick; int Node; SnowMutationSource Source; float OldBack, NewBack, OldTread, NewTread; double DeltaMass; }` (предаллокация при старте) фиксирует каждый источник изменения ячейки (`Foot`, `Tyre`, `Body`, `Shovel`, `Deposit`, `Yield`, `Repose`, `Snowfall`, `WindRefill`, `Saltation`, `Adopt`, `PredDecay`, `Gate`) без аллокаций.

## 3. Вертикальные срезы реализации (1 срез = 1 атомарный коммит)
1. **Срез 1 — Пластика, откос, сохранение массы и `#if SNOW_RD` трассировщик:** `SnowField.cs` (откос, `CommitTransfers`, ёмкость вала/обода, `pressedTread` шин, `TransferFrom`), `SnowField.Section.cs`, `SnowField.Tyres.cs`, `SnowField.Blade.cs`, `SnowMutationTrace.cs`. Приёмка: `T1`, `T4` (масса), `T5` офлайн + `VostokSnowVerify` 0 отказов.
2. **Срез 2 — Честная физика погоды:** `SnowField.cs` (`ApplySnowfall`, `CaptureWindblownSnow`, сальтация). Приёмка: `T4` целиком + `T1`/`T5` без регрессий.
3. **Срез 3 — MP-реконсиляция, детерминированный журнал и `0 B/frame` Contacts:** `SnowCheckpoint.cs`, `SnowReconciliation.cs`, `SnowJournal.cs`, `SnowField.cs` (предсказание/HOT), `WeatherService.cs`, `WeatherNetwork.Hybrid.cs`, `SnowRuntime.cs`, `SnowContacts.cs`, `Footfall.cs`, `WeatherClient.cs`. Приёмка: `T2`, `T3` (офлайн + живой MP `FIX==0`), `T5` (`0 B/frame`), полный `SnowPersistence.ps1` GREEN + `Check-VostokIntegrity.ps1 -Role Builder` GREEN.

## 4. Единственные разрешённые пути для билдера

Существующие исходники:
```text
Source/Shared/Weather/Snow/SnowField.cs
Source/Shared/Weather/Snow/SnowField.Section.cs
Source/Shared/Weather/Snow/SnowField.Tyres.cs
Source/Shared/Weather/Snow/SnowField.Blade.cs
Source/Shared/Weather/Snow/SnowContacts.cs
Source/Shared/Weather/Snow/SnowCheckpoint.cs
Source/Shared/Weather/Snow/SnowReconciliation.cs
Source/Shared/Weather/Snow/SnowJournal.cs
Source/Shared/Weather/Game/WeatherService.cs
Source/Shared/Weather/Game/WeatherNetwork.Hybrid.cs
Source/Shared/Weather/Game/SnowRuntime.cs
Source/Client/Footsteps/Footfall.cs
Source/Client/Weather/WeatherClient.cs
```

Создание разрешено только для:
```text
Source/Shared/Weather/Snow/SnowMutationTrace.cs
```

Производные бинарники только от штатной сборки:
```text
Windows/Client/VostokModClient.dll
Windows/Server/VostokModServer.dll
```

**Запреты и Non-Goals:** запрещены правки `tools/SnowVerify/**`, `tools/Check-VostokIntegrity.ps1`, `tools/Build-Vostok.ps1`, `tools/Verify-Vostok.ps1`, `AGENTS.md`, `docs/specs/SNOW_PERSISTENCE_SPEC.md`, `docs/specs/CURRENT_SPEC.md`, `Shaders/**`, `Content/**`, `C:\Steam\steamapps\common\Barotrauma`, XML-схем и форматов сохранений. Запрещены шейдерные костыли, 2D-оверлеи, координаты стенда в коде, искусственные таймеры заморозки ям, аллокации в горячем пути и ослабление порогов тестов. При недоступности API или нужного пути вне списка — немедленный `BLOCKER`.

## 5. Гейт приёмки и RED-критерии
- Команда: `pwsh -NoProfile -File tools/SnowVerify/Gates/SnowPersistence.ps1 -OutDir <run>` (плюс `pwsh -NoProfile -File tools/Check-VostokIntegrity.ps1 -Role Builder`).
- Обязательны `0` invalid fixtures, сверка SHA-256 + MVID, `T1..T5` PASS (офлайн + живой `baro_isolated` SP/MP), `1:1` киноленты и diff heatmap, `VostokSnowVerify` 0 отказов, `26/26` MGFX v8, `0` warnings.
