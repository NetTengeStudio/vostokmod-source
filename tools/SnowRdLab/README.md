# Проверка сечения снега

Запуск из D:\VostokMod в PowerShell 7. Требуются .NET 8, Python 3 с numpy, Pillow и matplotlib. На стенде пакеты установлены в D:\_AgentArtifacts\runs\snow_rd_py. Не используйте python -O. Первичное состояние до изменений хранится в red2. Сценарий stage.ps1 заменяет клиент, сервер и шейдеры только в изолированной копии. Остановите предыдущий тест этой копии перед повторным запуском.

```powershell
$env:PYTHONPATH='D:/_AgentArtifacts/runs/snow_rd_py'
$run='D:/_AgentArtifacts/runs/baro_isolated/VostokReview/snow_rd'
$v='tools/SnowVerify/bin/Release/net8.0/VostokSnowVerify.dll'
$env:VOSTOK_VERIFY_OUTPUT="$run/recheck-verify"
$env:GamePath='C:/Steam/steamapps/common/Barotrauma'
./tools/Build-Vostok.ps1 -Shaders -OutputRoot "$run/build"
if($LASTEXITCODE){throw 'build'}
./tools/SnowRdLab/stage.ps1
python tools/SnowRdLab/lab.py "$run/lab" "$run/red2/01_mi8_walk_macro_section.json"
if($LASTEXITCODE){throw 'lab'}
dotnet $v --sections "$run/red2/02_boots_closeup_macro"
if($LASTEXITCODE -ne 1){throw 'Unexpected RED exit code'}
python tools/SnowRdLab/test_sections.py "$run/red2"
if($LASTEXITCODE){throw 'Control audit failed'}
$env:VOSTOK_SNOW_RD='1'
$env:VOSTOK_SNOW_BENCH='0'
dotnet $v --review-sp "$run/walk-new"
if($LASTEXITCODE){throw 'walk'}
dotnet $v --truck-sp "$run/truck-new"
if($LASTEXITCODE){throw 'truck'}
$env:VOSTOK_SNOW_BENCH='1'
dotnet $v --review-sp "$run/perf-new"
if($LASTEXITCODE){throw 'bench'}
$env:VOSTOK_SNOW_BENCH='0'
$env:VOSTOK_SNOW_RD='0'
$env:VOSTOK_REVIEW_FOCUS='snow'
$env:VOSTOK_SNOW_LATE_SECTION='1'
dotnet $v --review-mp "$run/mp-new"
if($LASTEXITCODE){throw 'mp'}
./tools/SnowRdLab/audit.ps1 "$run/walk-new" "$run/truck-new" "$run/mp-new"
dotnet $v --intro-sp "$run/intro-new"
if($LASTEXITCODE){throw 'intro'}
```

Команда `vostok_snow_debug xray` в диагностической сборке ставит запрос на захват. Для отдельного кадра передайте полный путь без суффикса в `dotnet $v --sections <путь>`. Рядом с *_raw.png, *_pass1.png и *_section.json появится *_xray.png. Отсутствие входных данных завершает проверку ошибкой. Для обязательного набора используйте audit.ps1, он проверяет наличие каждого кадра. Тест глубины и контраста действует только на глубоком снегу с персонажем. Для грузовика дополнительная проверка в файле truck_macro_vehicle.json требует все три перекрытия 6–10 см.

Зелёный контур обозначает заднюю стенку, жёлтый — дно, оранжевый — переднюю кромку. Красные штрихи показывают стыки, круги — нарушения. Голубые рамки построены по проекциям стоп или шин. Бирюзовые стрелки показывают интеграл изменения массы относительно начального состояния, в том числе вклад вертикальных источников. Это оценка переноса. JSON содержит все узлы карты.

Офлайн-лаборатория проверяет сокращённую модель, C#-тесты SectionTests.cs проверяют код игры. Для повторного запуска используйте отдельное имя каталога захватов. Протокол расчёта шероховатости и яркости находится в sections.py.
