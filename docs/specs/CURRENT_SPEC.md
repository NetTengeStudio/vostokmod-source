# Границы света и проверка запуска ВОСТОК-10
База b0cc3fa плюс правка PeopleHost. Старая выборка EmitterPS переключает 3 сравнения по целым лучам, VisibilityPS линейно увеличивает ячейки 12.5 см. RED — скачок между углами на краю тени, излом наклона на ячейках. GREEN — непрерывная видимость, неизменная яркость в однородной области, нулевая видимость за сплошной стеной. Никаких изменений протокола и игровых ID. Измерить на исходной и новой выборке, проверить парный запуск, сравнить ночь и день. Без аллокаций CPU. Если API отсутствует, остановить зависимую часть.
Разрешены docs/design/smooth-light.md, Shaders/skylight.fx, производные Shaders/skylight_dx11.mgfxo и Shaders/skylight_opengl.mgfxo. Не трогать тесты и защищённые файлы.
## Ми-8, клиент DX11
База a89fb0c8b4fc81c5d224c233fbefe511a9ac33c0. ВОСТОК-10, item 2297, профиль 2, SP и локальный MP. RED по отчётам 122 и 124 и коду 1594–1600, 2022–2069 — два MSAA resolve при одном проходе геометрии. Воспроизведение DeviceHung отдельно, связь с RED не установлена. Цель — один resolve без отличий RGBA, сохранить все выборки, тени и слои кабины, 0 новых B/frame.
Разрешённые исходники
Source/Client/Vehicles/BOV/Presentation/VehicleMeshRenderer.cs
Source/Client/Vehicles/BOV/Presentation/VehicleMeshLighting.cs
Производные Windows/Client/VostokModClient.dll и Windows/Client/VostokModClient.pdb. Сервер не менять.
Не менять настройки, шейдеры, тесты, лимиты и пороги. Проверка dotnet run -c Release в D:/_AgentArtifacts/runs/mi8_dx_171226, gpu.log. Контроль 8 фаз, 256/1536/3072, исходный тест exit 0 для эквивалентности. Сверить SHA, Builder, SnowVerify, diff. Отдельно проверить сцену 3 минуты или отметить блокировку изолированного клиента при отсутствии зависимостей. Не запускать Steam-копию.
