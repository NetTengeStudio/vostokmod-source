# Освещение и 2.5D-снег

## Порядок кадра

- Ванильный `BarotraumaClient/ClientSource/Screens/GameScreen.cs:394,460–472,547,562–568`
  вызывает RenderLightMap, рисует мир, затем умножает его на LightMap при LightingEnabled.
- В `Source/Client/Weather/WeatherClient.cs:66–81` установлены Harmony-перехваты.
  WeatherLight.BeforeLightMap готовит окружение. AfterLightMap вызывает
  SkyLightRenderer.CompositeWithLightMap и возвращает результат в нативную карту.
- `Shaders/skylight.fx:422,626–668` хранит видимость неба, солнца, луны в RGB.
  ResolveCombinePS сохраняет лампы, добавляет солнце × G, луну × B, отражения и локальный свет.
  Снаружи участвует ambient × R. Маска стен отсекает добавку. Ночью важны B и лампы.
- `WeatherClient.BackgroundAfter` рисует Pass 0 перед DrawPaintedColors.
  После персонажей Cover рисует Pass 1 перед DrawFront. Оба проходят умножение LightMap.
- `SnowSurfaceRenderer.Draw:377–421` передаёт дневной фактор с облачностью в Sun.z,
  карту в LightMapTex и при успешной композиции IlluminationTarget в SkyVisibilityTex.
  Отдельный проход маски не получает LightMap.

## Где искать ночное свечение под машиной

- `Shaders/snow.fx:695–719` в ChainCoverPS читает G для прямого солнца.
  lmLuma влияет на вспышки через lmFlash. При нулевом localSun в litFactor остаётся
  0.62 × wrapLit, а polarShadow задаёт светлое альбедо.
- В строках 737–764 сохраняются добавки на кромках и в колее.
  В 802–827 мокрый блик добавляется без brightLightDrive, skyNeutral меняет цвет лишь на 10%.
  Здесь нет отдельной маски контакта от 3D-корпуса. ShadowPool обслуживает сам меш.
- Это места риска, точный вклад в ночной кадр пока не измерен. Светлое альбедо само по
  себе не доказывает ошибку. Сопоставь один пиксель до и после умножения, LightMap,
  видимость и финальный кадр с машиной и без при неизменной экспозиции.
  Избегай двойного умножения и пятен под колёсами. Фары подключай через LightSource.

## Два разных LIGHT.ZoomMotionTemporalStabilityGate

- `tools/LightRdLab/light_gates.py` проверяет кадры двери, панорамы и зума.
- `tools/SnowVerify/LightOverhaulTests.cs` проверяет пять дверей, ревизию, время и GC.
  Первый переход раньше выделял 616 B на рост WeatherGrid.editedPaths от 0 до 64.
  Теперь Seal резервирует gateCellCount. Измеряются отдельно первые 32 и следующие 60 тиков.
  Предел обоих окон 0 B. Для других размеров карт измерения повторяются.
