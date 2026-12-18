# VostokMod

Работай из `D:\VostokMod` в PowerShell 7 (`$env:GamePath='C:/Steam/steamapps/common/Barotrauma'`). Перед изменениями прочитай `git status -sb` и `git rev-parse HEAD`.
- Сохраняй чужую работу. Запрещены `git reset --hard`, массовое удаление файлов и **`git push`** (включая ветки и теги).
- Не перемещай опубликованные теги и не трогай `checkpoint/pre-astra-overhaul`.
- Ничего не устанавливай в игру из `tests/**/bin`. Живой стенд: `D:\_AgentArtifacts\runs\baro_isolated` (не запускай автотесты в Steam-копии).

## Приоритетная навигация и быстрая итерация (ОБЯЗАТЕЛЬНО)

**НЕ читай массово десятки файлов и не вычитывай целиком исходники движка (`GameScreen.cs`, `LightManager.cs`, `Ragdoll.cs`, `HumanoidAnimController.cs`) или God-файлы (`SnowField.cs` 3500 LOC, `VehicleMeshRenderer.cs` 2600 LOC).**
Сначала используй локальный индекс `tools/vostok-index.ps1` (~0.3 с) и автокарты `docs/maps/*.md`, затем открывай только нужные диапазоны строк:

```powershell
pwsh -NoProfile -File tools/vostok-index.ps1 find <Symbol>                      # точные file:start-end
pwsh -NoProfile -File tools/vostok-index.ps1 outline <FileOrClass>              # скелет методов со строками
pwsh -NoProfile -File tools/vostok-index.ps1 impact <SymbolOrShader>            # Harmony-хуки + шейдеры + вызовы
pwsh -NoProfile -File tools/vostok-index.ps1 engine <Type>[.<Member>] --client  # API и private-поля Barotrauma.dll
pwsh -NoProfile -File tools/vostok-index.ps1 verify-harmony                     # сверка Harmony-таргетов с движком
pwsh -NoProfile -File tools/vostok-index.ps1 check-clamp                        # проверка Math.Clamp/MathF.Clamp
```

Для повседневной сборки, инкрементальных/параллельных шейдеров, секундных стражей (61 XML + PE Server + `Math.Clamp`) и автообновления индекса используй **`tools/Fast-Vostok.ps1`**:

```powershell
pwsh -NoProfile -File tools/Fast-Vostok.ps1 -Deploy                                              # инкрементальный билд (~1-2с) + индекс
pwsh -NoProfile -File tools/Fast-Vostok.ps1 -Target Client -Deploy                               # только клиент
pwsh -NoProfile -File tools/Fast-Vostok.ps1 -ShadersOnly -ShaderFilter snow -Deploy -ReloadShaders # 2с цикл шейдера
pwsh -NoProfile -File tools/Fast-LiveTest.ps1 -Action start -QuickStart "ВОСТОК-10"              # ~15с изолированный стенд
```

## Карта доменов (Progressive Disclosure)

Открывай только карту текущей задачи. Полный справочник — [CODEX-MAP.md](docs/CODEX-MAP.md), контракт проходов — [ARCHITECTURE_CONTRACT.md](docs/ARCHITECTURE_CONTRACT.md), полный регламент приёмки и QA — [ACCEPTANCE.md](docs/gates/ACCEPTANCE.md).

- **Снег (2.5D)**: [docs/maps/snow.md](docs/maps/snow.md), [lighting_and_snow.md](docs/architecture/lighting_and_snow.md) (`Source/Shared/Weather/Snow/`, `Shaders/snow.fx`).
- **3D-техника / K-4310**: [docs/maps/vehicles_bov.md](docs/maps/vehicles_bov.md), [3d_vehicles.md](docs/architecture/3d_vehicles.md) (`Source/{Shared,Client}/Vehicles/BOV/`, `vehicle_surface.fx`).
- **Свет и шейдеры (13 `.fx` → 26 MGFX v8)**: [docs/maps/lighting_shaders.md](docs/maps/lighting_shaders.md), [lighting_and_snow.md](docs/architecture/lighting_and_snow.md).
- **Сеть 16p / Hybrid MP**: [docs/maps/network_wire.md](docs/maps/network_wire.md), [vostok-net16.md](docs/design/vostok-net16.md).
- **Диагностика, команды и Harmony-хуки**: [docs/maps/diagnostics_commands.md](docs/maps/diagnostics_commands.md), [docs/maps/harmony_hooks.md](docs/maps/harmony_hooks.md).
- **Персонажи и предметы**: [ragdoll_and_items.md](docs/architecture/ragdoll_and_items.md) (`VostokSnowShovel.cs`, `ShovelMotion.cs`).

## Незыблемые инварианты (подробности в [ACCEPTANCE.md](docs/gates/ACCEPTANCE.md))

- **NATIVE ONLY**: никаких 2D-оверлеев (`SpriteBatch`/GUI) поверх 3D-техники; новая диагностика только под `#if SNOW_RD`; свет не дублировать поверх готового кадра; анимацию оценивать по мировым координатам костей после `Ragdoll.Update`.
- **0 B/frame** на горячем пути; `0` предупреждений компилятора; никаких хардкод-координат тестовой сцены в продукте.
- **Client-Instant Feel**: локальные VFX/звуки/анимации не ждут сетевых батчей (`SnowJournal`), сервер тихо валидирует состояние мира.
- **No Sterile Passes**: геймплей/визуал принимаются только после живого гейта на склонах `ВОСТОК-10` (подробно в [ACCEPTANCE.md](docs/gates/ACCEPTANCE.md)).
- **BLOCKER > WORKAROUND**: при нехватке ассета/API — честный `BLOCKER` с двумя чистыми вариантами, без заглушек.
- **Astra → Neon → Astra**: при работе по `docs/specs/CURRENT_SPEC.md` соблюдай белый список и прогоняй `tools/Check-VostokIntegrity.ps1 -Role Builder`.

## Команды финальной приёмки и релизной проверки

- Чистая релизная сборка + все 26 шейдеров: `pwsh -File tools/Build-Vostok.ps1 -Shaders -OutputRoot D:/_AgentArtifacts/runs/vostok_build`
- Целостность: `pwsh -File tools/Check-VostokIntegrity.ps1 -Role Builder`
- Тесты / Сеть / Живой обзор: `dotnet run --project tools/SnowVerify -c Release` (`-- --net16`, `-- --review-sp D:/_AgentArtifacts/runs/baro_isolated/VostokReview/snow-check`)
- Офлайн-приёмка: `dotnet test tests/Vostok.ReworkAcceptance/Acceptance.proj --no-restore` и `python3 tests/Vostok.CompileCheck/verify.py --game 1.15.40.0`
- Кадры и логи держи в `captures/` или `D:\_AgentArtifacts`. Не коммить кэши и `bin/obj`. Разделяй в отчёте сборку, офлайн-тест, повтор по архиву и живую проверку.
