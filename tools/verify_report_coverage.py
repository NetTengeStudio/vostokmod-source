#!/usr/bin/env python3
"""Build/verify the offline Vostok diff ledger from immutable Git objects.

Final: python tools/verify_report_coverage.py --repo . --after <commit> [--write]
Preview: add --tree <staged-tree-id>; optional --preview-telemetry <path> is never final evidence.
The atlas must not be in the history it describes: pin --after if committing atlas files later.
Python stdlib + git only. Default (without --write) is read-only and compares the *entire* payload.
"""
from __future__ import annotations

import argparse
import ast
import hashlib
import json
import math
import os
import re
import subprocess
import sys
import tempfile
from collections import Counter
from pathlib import Path, PurePosixPath
from xml.parsers.expat import ParserCreate

BASE = '15949e4a6b1a6604cd184c0d7c2790d22fb54bf1'
MAIN = '8e13288c2047a940713f205c6ba940b199e14f3b'
BEFORE_PATH = 'docs/telemetry/baseline_before.json'
AFTER_PATH = 'docs/telemetry/after_rework.json'
STATUS = dict(A='Added', M='Modified', R='Renamed', D='Deleted', C='Copied', T='Type changed')
PHASE_A, PHASE_B, BOTH = 'phase_a_15949e4', 'phase_b_rework', 'both'
BUG = dict(lighting='overexposure', snow='snow_continuity', truck='truck_physics')

# Pairs are review notes about the actual main→target comparison, NOT claims
# of an observed crash. Git hunks below remain the authoritative source.
SOURCE_NOTES = {
    'sky.fx': ('Дальний слой и цветовой выход были связаны со старым контрактом композиции.', 'Дальняя радиансная прослойка для безопасного фона; цвет кодируется перед записью в Color.'),
    'skylight.fx': ('Атмосферный resolve вычитал native clear, перекодируя уже совмещённую карту.', 'Собственный resolve сохраняет RGB native; необязательная мощность проходит через EV и мягкое плечо до предела свободного SDR-диапазона.'),
    'snow.fx': ('Узкая кромка жила на разных порогах, и маска могла оставлять несогласованное покрытие.', 'Уточнены alpha/условия тонкого переднего покрова; материал остаётся до штатного умножения света.'),
    'vostok_post.fx': ('Нулевой сигнал и предел ореола зависели от прежней нормализации входа.', 'Цвет ограничивается запасом исходного SDR; альфа сохраняется, DC и premultiplied веса не превращаются в сложение уровней.'),
    'weather.fx': ('Путь света и плотность сильнее зависели от пункта наблюдения и экранного размещения.', 'Параллельные ортографические слои, периодическое мировое поле и отсечение по реальной проницаемости; рассеяние после карты света, до LOS.'),
    'VisualSettings.cs': ('Не было отдельного EV для дополнительной мощности, независимого от штатных ламп.', 'Ограниченный scalar EV и безопасные настройки: существующие сценовые параметры не имитируют глобальный HDR.'),
    'GpuPipelineProbe.cs': ('Небо, карта света и финальная сцена не всегда различались как отдельные точки доказательства.', 'Захват раздельных проходов, форматов и границ; можно проверить, что именно было показано до/после композиции.'),
    'InEngineDiagHost.cs': ('Захвату не хватало привязки результата к конкретному входу и условиям прогона.', 'Зарегистрированы параметры контрольного кадра и артефакты доказательства; это код диагностического стенда, не новый игровой захват.'),
    'InspectorFrame.cs': ('Единого frame-буфера F8 с конечным числом отметок и стадиями не было.', 'Ограниченное состояние инспекции на кадр: стадии, отметки, отсев, типы измерений.'),
    'InspectorMetrics.cs': ('Разрозненные пробы не измеряли SDR и FP16 как разные величины.', 'Детерминированные выборки Y′, белого и клиппинга плюс отдельное представление линейной мощности; поддержка ограничения чтений.'),
    'InspectorModule.cs': ('Не было выделенного владельца горячей клавиши и данных F8.', 'Локальная SP-диагностика, edge toggle F8, команды, управление capture/teardown и подписками.'),
    'InspectorRenderer.cs': ('Общая карта, split-проходы и координаты курсора не были сведены вместе.', 'Оверлей показывает фактические pass-текстуры и отметки в отфильтрованных координатах; не вмешивается в штатный LOS.'),
    'VisualEvidence.cs': ('Было сложнее установить происхождение кадров, эффектов и связанного бинарника.', 'Метаданные доказательства связывают кадры и ресурсы с версиями и контрольными суммами.'),
    'VostokPostProcess.cs': ('Промежуточный bloom не имел отдельного явного представления принадлежности и метрики.', 'Безопасные private targets/кеш эффектов, публикация диагностики, явный SDR-характер post-LOS прохода.'),
    'TruckPlumes.cs': ('Выбросы могли следовать управляющему сигналу или показателям без контекста реального труда двигателя.', 'Визуальный выброс привязан к вычисленной работе двигателя с непрерывной реакцией, без изменения сил кузова.'),
    'TruckRideLead.cs': ('У водительского обзора не было отдельного предиктора дорожной цели.', 'Velocity lead с аналитической критической пружиной, ограничением viewport и сбросом на камере-cut.'),
    'TruckRoadCamera.cs': ('Ваниль следила за базовой целью; инерционная тряска не давала прогнозируемого обзора дороги.', 'Точечная поправка к штатной водительской цели К-4310, только при владении камерой; reset при выходе, паузе/смене контекста.'),
    'TruckVisualPose.cs': ('Графический ход мог строиться по вторичному беззнаковому значению и не совпадать с физической ступицей.', 'Локально поза берётся из решённых осей и прогноза по наклонной опоре; удалённый ход явно ограничен старым форматом.'),
    'WheelSnowFx.cs': ('Реплика и локальная опора не одинаково подтверждали нагрузку, скольжение и наличие снега.', 'Эффект колеса учитывает контакт, полезную нагрузку, работу сдвига и реальную опору; оценка реплики остаётся отдельно.'),
    'WheelSnowVisuals.cs': ('Графический источник мог идти от несовпадающей точки контакта или сигнала следа.', 'Реактивное отображение следует видимой оси и решённой опоре; не подменяет состояние почвы.'),
    'SkyLightRenderer.cs': ('Сборка небосвета могла переиспользовать нативную карту как цель и не отличать новый ABI.', 'Частные FP16/Color RT, проверка типов эффекта и отдельная публикация линейной мощности, карты ответа и безопасного фона.'),
    'SnowBloomBridge.cs': ('Были пустые входы lifecycle и риск протянуть старый слой в чужой кадр.', 'Оставлена реальная ветка фильтрации bloom, связанная с разрешённым кадром и сбросом отказа.'),
    'SnowChainMesh.cs': ('Тонкая кромка основывалась на отдельном пороге геометрии.', 'Видимый передний слой использует уточнённую область покрытия; physical profile не переписывается графикой.'),
    'SnowParticles.cs': ('Косметические контактные частицы могли брать укрытие только из приблизительной классификации центра.', 'Отсев по актуальному мировому укрытию/границам; массы поверхности оптические частицы не меняют.'),
    'SnowSurfaceRenderer.cs': ('Разные правила тонкой видимой кромки мешали сопоставить задний и передний покров.', 'Согласована тонкая кромка в материале и вызове рендера; сохранены физическая толщина и нативный LOS.'),
    'StationLights.cs': ('Раньше дополнительные источники пересекались с ownership штатной карты.', 'Учитываются только неповторяющиеся модовые источники, мощность и направленная составляющая в отдельной сетке.'),
    'VostokFootDebris.cs': ('Оптический мусор после ребейза мог сэмплироваться в старом локальном кадре.', 'Ребейз меняет базис без смены мирового трека; укрытие проверяется в текущем пространстве.'),
    'VostokWeatherWake.cs': ('След и частицы зависели от базиса видовой области.', 'Представление сохраняет мировую историю и меняет только координаты вывода, с защитой от устаревшей геометрии.'),
    'WeatherBackdropContract.cs': ('Не было IL-контракта именно для безопасной фоновой цели, используемой LOS.', 'Однозначный поиск producer/consumer renderTargetBackground, проверка меток и fallback без подмены LOS.'),
    'WeatherClient.cs': ('Клиент связывал жизненный цикл эффекта, снимок погоды и несколько переходов сцены менее явно.', 'Согласованное владение frame/device, back/front/LOS и временными базисами; регистрация погодных адаптеров обратима.'),
    'WeatherLight.cs': ('Границы кандидата/публикации карты оставляли неоднозначность при частичной сборке кадра.', 'Атомарная пара safe backdrop/private light map; native остается доступной, отдельные lifetime и диагностика стадий.'),
    'WeatherLightHalos.cs': ('Не все внешние и дополнительные источники имели одинаковый guard области и расчёт принадлежности.', 'Уточнён отбор источников и ресурсная граница; не дублировать включённую штатную лампу.'),
    'WeatherPainter.cs': ('Видовая проекция и история оптического поля были связаны; старый путь фронтального тумана допускал экранный градиент.', 'Ортографический world-mask, единая фаза, плавающая точка после локализации, очистка привязок и согласованное premultiplied рассеяние.'),
    'WeatherScenePipeline.cs': ('Распознавание позиции карты/LOS и ветвлений зависело от старых соседних инструкций.', 'Точный адаптер DrawMap с проверкой site и ветвей, сохранением штатной схемы LOS и cleanup.'),
    'SceneInspection.cs': ('Производители не имели общего клиента отладки с явными пространственными и RT единицами.', 'Минимальный ABI IDebugVisualLayer, InspectPass и InspectLine под CLIENT+SNOW_RD.'),
    'FaultPolicy.cs': ('Необязательные ошибки и критические остановки могли обрабатываться слишком похожим способом.', 'Разделены ожидаемый отказ совместимости, разовый нефатальный сигнал и необратимая ошибка.'),
    'ModCommands.cs': ('Отключение дочерней функции могло оставить прежний контекст регистрации команды.', 'Команды принадлежат конкретному владельцу и снимаются вместе с ним без удаления чужих.'),
    'ModLog.cs': ('Повторимый нефатальный сбой мог попадать в тяжелый путь ошибки.', 'Отдельный путь диагностики без модального отказа приложения.'),
    'ModuleCatalog.cs': ('Не существовало независимого клиента Inspector в плане модулей.', 'План содержит отдельный client-only Inspector под диагностической сборкой.'),
    'ModuleHost.cs': ('Транзакция хоста хуже различала отказ владельца и необязательного дочернего адаптера.', 'Дочерние владельцы, уникальные ID, точечная публикация и откат/teardown без вмешательства в чужие хуки.'),
    'PatchGuard.cs': ('Перехват ошибок мог маскировать исходное исключение или чрезмерно разбирать патчи.', 'Упрощённое владение и безопасный выход; ошибки целевого вызова не выдаются за отказ необязательной функции.'),
    'GroundProbe.cs': ('Для совместного расчёта не хватало отдельно сохраненной точки реакции на поверхности.', 'Сохранён фактический contact point опоры для производной и приложения противоположной реакции.'),
    'TruckAxleFrame.cs': ('Общего хода/геометрии оси для решателя и отображения не было.', 'Ступица и знаковый ход в едином pre-step кадре, проекция на промежуточный подвижный контакт.'),
    'TruckBellyFootprint.cs': ('Полосы днища опирались на менее точное масштабирование проекции кузова.', 'Восемь нагрузочных полос проектируют фактический отпечаток; площадь согласована на разных курсах.'),
    'WheelSupportSolver.cs': ('Уже существовали связанные нормальные реакции, но касательная нагрузка общей опоры не учитывала все оси.', 'Элементы динамического отклика и ограниченный контакт дополняют связанные реакции; единицы СИ сохранены.'),
    'WheeledDiagnostics.cs': ('Пакетный ход терял знак, а диагностика не показывала решение и оценку раздельно.', 'Строки и F8-отметки отличают локальный signed pre-step от legacy-оценки; векторы реальных сил.'),
    'WheeledDrive.cs': ('При общей динамической платформе учитывалась только прежняя/диагональная касательная реакция.', 'Взаимный отклик осей, нормальный вклад в скорость платформы и совместная тяга; без второго World.Step.'),
    'WheeledDynamics.cs': ('Моменты, точка контакта и поза могли иметь разные границы; динамическая поверхность неполно участвовала в решении.', 'Общая осевая рамка, реальные рычаги и связанные реакции; сила и снег коммитятся по одному решению.'),
    'VehiclesModule.cs': ('Не было отдельной ограниченной точки установки камеры дорожного грузовика.', 'Опциональное подключение только гражданской камеры; не влияет на физику других машин.'),
    'VostokAssemblyMetadata.cs': ('В исходной сборке отсутствовало явное значение метаданных GameVersion.', 'Добавлена привязка совместимости; проверять фактические метаданные продукта отдельно от компиляции.'),
    'VostokPlugin.cs': ('Частичный отказ и статус могли сообщаться тяжёлым игровым каналом.', 'Необязательный отказ логируется без разрушения работающих модулей.'),
    'SnowRuntime.cs': ('При изменении геометрии профиль мог стать доступным раньше согласованного снимка.', 'Публикация поверхности и геометрии по согласованному commit-моменту; ожидание полного набора.'),
    'WeatherNetwork.Hybrid.cs': ('Промежуточное состояние могло получить видимость в hybrid-пути.', 'Кандидат применяется атомарно только после успешной сборки; действующая версия не сбрасывается во время публикации.'),
    'WeatherNetwork.cs': ('Рендерная и сетевая границы заменяли ресурсы в разных фазах.', 'Чтение, публикация и выход кадра разделены; пакетный формат остаётся прежним.'),
    'SnowField.Transfer.cs': ('У переноса старый донор мог участвовать более одного раза без предела общей массы.', 'Распределение по пересечению интервалов несущего профиля, ограничение донора и отдельный учёт остатка.'),
    'SnowField.cs': ('В том же файле жил прежний перенос ближайшего состояния.', 'Удалён старый путь, единым владельцем консервативного переноса является SnowField.Transfer.'),
    'SnowTopology.cs': ('Сопоставление ячеек не всегда исходило из устойчивой идентичности профиля опоры.', 'Добавлены устойчивые ключи/координаты при переносе поверхности и ограничения между уровнями.'),
    'SnowPhysics.cs': ('Снегу не хватало общего запроса проницаемости в координатах слоя.', 'Единая проверка физического укрытия для мировой частицы и её оптического изображения.'),
    'SnowVolume.cs': ('Положительный wrap уже был; но шаг среды брал воздух из зависящих от камеры периодических образов.', 'Снежные метки живут в мировой решётке с устойчивым ID; к камере относятся только выборка/проекция и непрерывный LOD.'),
    'WeatherAirflow.cs': ('Подвижная область представления могла влиять на поле, питающее движение.', 'Отдельные simulation bounds и рассчитанный мировой отклик; таймер камеры не ведёт физический шаг.'),
    'WeatherParticles.cs': ('История drift, опора и видовой банк могли смешиваться, а старый X не гарантировал тот же настил.', 'Мировой слой и опорные слоты с непрерывной фазой, идентичностью поверхности и отдельной проекцией.'),
    'WeatherViewField.cs': ('Маска могла получить поле/координаты соседней эпохи или неверно продолжить выборку за зоной.', 'Согласованы границы подготовленного поля и видового окна; неопознанная зона остается нейтральной.'),
    'MapModule.cs': ('Фиксация MainSub была шире, чем разрешенная карта станции.', 'Явный opt-in и локальный lease типа тела, возврат владения при окончании раунда и отказе.'),
    'PluginInfo.xml': ('Базовая декларация сборок должна соотноситься с инфраструктурой нового плагина.', 'Изменение декларации видно в diff; наличие сборок и целевая платформа проверяются отдельно.'),
    'filelist.xml': ('Декларация пакета и реальное исходное дерево различаются по доступным ассетам.', 'Точный diff манифеста без подстановки отсутствующих ресурсов игры.'),
}

DOC_NOTES = {
    'AGENTS.md': ('Старые команды ссылались на недоступный стенд и не различали приемку исходников и живого кадра.', 'Проверяемые входы/команды, ownership, честная граница живого релиза, запрет подменять доказательства.'),
    'docs/ARCHITECTURE_CONTRACT.md': ('Системные границы отрисовки, пространства и точек измерения раньше не были заморожены общим документом.', 'Единый граф, метрики, ABI и непересекающиеся права записи.'),
    'docs/AI_POSTMORTEM.md': ('Недостаток доказательств мог исчезнуть за общими статическими выводами.', 'У каждой корневой причины есть контрпример, требуемый тест и явно невыполненная реальная проверка.'),
    'docs/architecture/visual-release-gate.md': ('Обычный кадр без происхождения не доказывал исправление границы.', 'Воспроизводимый release-gate с RT, несколькими аспектами/координатами и происхождением кадров.'),
    BEFORE_PATH: ('Не было зарегистрированного исходного замера и разделения типов доказательства.', 'Снимок точного 15949e4: формулы отдельно от стенда, исторических PNG и отсутствующих игровых данных.'),
    AFTER_PATH: ('Не было совместного набора контрольных рядов после рефакторинга.', 'Экспорт точных стендовых чисел: свет, снег, колесная система, инспектор и результаты команд; непроверенный live отдельно.'),
}

# family: (problem / previous blind spot, gate and verified scope, primary complaint)
TEST_NOTES = {
    'Vostok.CompileCheck': ('Нужна воспроизводимая проверка API, отдельных клиент/сервер и диагностического профиля.', 'Проверки сборки, Native IL и интерфейсов по версиям; не запуск полной игры.', 'architecture'),
    'Vostok.EngineIL': ('Имя метода само по себе не доказывает положение вставки или отсутствие повторного World.Step.', 'Настоящий IL и уникальные места backdrop/LightMap/LOS; порядок нативного шага.', 'architecture'),
    'Vostok.InspectAcceptance': ('Без теста F8 можно принять stale frame, неверную выборку белого или выделения за рабочий инструмент.', 'Границы on/off, захват фаз и pointer/SDR/FP16-метрики, teardown и бюджет прогретого пути.', 'architecture'),
    'Vostok.Lifecycle': ('Успешная загрузка не доказывала очистку частичного отказа с чужим Harmony-владельцем.', 'Проверки отката дочернего владельца, загрузки/повторного входа и прекращения команд/хуков.', 'architecture'),
    'Vostok.MapScope': ('Нужна регрессия выхода из opt-in станции и отказа при совпадении чужих владельцев.', 'Реальный HarmonyX + Farseer: смена карты, восстановление типа и защита штатной лодки.', 'architecture'),
    'Vostok.MapScope.Api': ('Один runtime-стенд не доказывал совместимость сигнатур.', 'Проект проверки MapModule против совместимых engine reference assemblies.', 'architecture'),
    'Vostok.ReworkAcceptance': ('Разрозненные логи усложняли обязательный контроль и происхождение after-чисел.', 'Единая dotnet test-цель, реальные HLSL входы и офлайн JSON с входными digest/ограничениями.', 'architecture'),
    'Vostok.SnowContinuity': ('Старое сравнение двух проекций пропускало зависимость Advance от истории камеры.', 'Два одинаковых потока с разными траекториями камеры, мировые ID, четыре квадранта, zoom/rebase и численный предел шага.', 'snow_continuity'),
    'Vostok.SnowTopologyTransfer': ('Без близких многоуровневых опор и пересборки невидимо удвоение или перемещение снега.', 'Баланс массы и сохранение ID опоры при remesh, gate/публикация и клиентская непрерывность.', 'snow_continuity'),
    'Vostok.TruckAcceptance': ('Плоский статический стенд не ловил общий динамический настил, сброс и удар.', 'Реальные Farseer тики, контрольная матрица/реакция, телеметрия позы, сил и силовой установки.', 'truck_physics'),
    'Vostok.TruckDynamics': ('Высоту спрайта нельзя принять за высоту физической оси и контакт.', 'Синтетические Farseer нагрузки, опоры и колея; no-alloc и знаковый ход при разных проекциях.', 'truck_physics'),
    'Vostok.TruckPoseStep': ('Одной оценки покоя недостаточно для проверки контакта перед движением World.Step.', 'Реальный WheeledDynamics.Step + тики движка; dry hub, радиус и пределы хода.', 'truck_physics'),
    'Vostok.VisualGate': ('Ручная оценка кадра не обнаруживала подмену профиля/MVID и одномерную маску.', 'Валидатор исходных артефактов и самотесты швов, цветовых форматов, фаз и происхождения.', 'overexposure'),
    'Vostok.WeatherPhysics': ('Статическая формула не доказывала, что shader входит в правильный профиль и непрерывен на GPU-подобном стенде.', 'Реальные исходники HLSL двух ветвей, тестовые карты/фаза и модель смешивания; не MGFX/игра.', 'overexposure'),
}

TEST_LINKS = {
    'lighting': ['tests/Vostok.WeatherPhysics/check_effects.py', 'tests/Vostok.WeatherPhysics/check_optics.py', 'tests/Vostok.ReworkAcceptance/light.py'],
    'snow': ['tests/Vostok.WeatherPhysics/Program.cs', 'tests/Vostok.SnowContinuity/Program.cs', 'tests/Vostok.SnowTopologyTransfer/Program.cs'],
    'truck': ['tests/Vostok.TruckDynamics/Program.cs', 'tests/Vostok.TruckPoseStep/TruckPoseStep.cs', 'tests/Vostok.TruckAcceptance/TruckAcceptance.cs'],
    'architecture': ['tests/Vostok.Lifecycle/Program.cs', 'tests/Vostok.EngineIL/Program.cs', 'tests/Vostok.SceneAdapter/Program.cs'],
    'inspector': ['tests/Vostok.InspectAcceptance/Program.cs', 'tests/Vostok.Lifecycle/Program.cs'],
    'docs': ['tests/Vostok.ReworkAcceptance/run.py', 'tests/Vostok.VisualGate/visual_gate.py'],
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def text(data):
    return data.decode('utf-8', 'surrogateescape')


def zfields(data):
    if not data:
        return []
    require(data.endswith(b'\0'), 'expected NUL-delimited git records')
    return data[:-1].split(b'\0')


class Git:
    def __init__(self, path):
        self.path = Path(path).resolve()
        self._blobs = {}

    def run(self, *args, missing=False):
        env = dict(os.environ, LC_ALL='C', GIT_OPTIONAL_LOCKS='0', GIT_NO_REPLACE_OBJECTS='1')
        p = subprocess.run(['git', '-C', str(self.path), '-c', 'core.quotePath=false', '-c',
                            'diff.suppressBlankEmpty=false', '-c', 'color.ui=never', *args],
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
        if p.returncode and missing:
            return None
        if p.returncode:
            raise ValueError(f'Git {args[0]} failed: {text(p.stderr).strip()}')
        return p.stdout

    def rev(self, ref, expected):
        return text(self.run('rev-parse', '--verify', '--end-of-options', f'{ref}^{{{expected}}}')).strip()

    def diff(self, lo, hi, *flags):
        return self.run('diff', '--no-ext-diff', '--no-textconv', '--ignore-submodules=none',
                        '--no-color', '--find-renames=50%', '-O/dev/null', *flags, lo, hi, '--')

    def paths(self, rev, prefix):
        return {text(p) for p in zfields(self.run('ls-tree', '-r', '-z', '--full-tree', '--name-only', rev, '--', prefix))}

    def blob(self, oid):
        if not oid or not oid.strip('0'):
            return b''
        if oid not in self._blobs:
            self._blobs[oid] = self.run('cat-file', 'blob', oid)
        return self._blobs[oid]

    def read(self, rev, path):
        return self.run('show', f'{rev}:{path}', missing=True)


def status_rows(g, lo, hi):
    it = iter(zfields(g.diff(lo, hi, '--name-status', '-z')))
    rows = {}
    for flag in it:
        code = text(flag)
        a = text(next(it))
        b = text(next(it)) if code[0] in 'RC' else a
        require(b not in rows, f'duplicate git status destination: {b}')
        rows[b] = (code, a if code[0] != 'A' else None, b if code[0] != 'D' else None)
    return rows


def raw_rows(g, lo, hi):
    it = iter(zfields(g.diff(lo, hi, '--raw', '--no-abbrev', '-z')))
    rows = []
    for raw in it:
        old_mode, new_mode, old_blob, new_blob, flag = text(raw[1:]).split()
        a = text(next(it))
        b = text(next(it)) if flag[0] in 'RC' else a
        rows.append(dict(path=b, old_path=a if flag[0] != 'A' else None,
                         new_path=b if flag[0] != 'D' else None, status=STATUS.get(flag[0], flag[0]), status_code=flag,
                         old_mode=old_mode, new_mode=new_mode, old_blob=old_blob, new_blob=new_blob))
    return rows


def nums(g, lo, hi):
    it = iter(zfields(g.diff(lo, hi, '--numstat', '-z')))
    stats = {}
    for row in it:
        plus, minus, path = row.split(b'\t', 2)
        if not path:
            next(it)  # source of rename; --name-status and raw validate it independently
            path = next(it)
        p = text(path)
        require(p not in stats, f'duplicate numstat path: {p}')
        stats[p] = tuple(None if n == b'-' else int(n) for n in (plus, minus))
    return stats


HUNK = re.compile(r'^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(?: |$)')
SENSITIVE_PATH = re.compile(r'(?i)(?:^|/)(?:weapons?|combat|ballistics|warfighting|gunfire)(?:/|[A-Z0-9._-])|'
                            r'(?:Missile|Projectile|Weapon|Ballistic|Gunfire|FireControl|Countermeasure|LaserDesignator|FireSupport|ActiveProtection)')


def hunk_sections(patch):
    sections = []
    for raw in patch.split(b'\n'):
        if raw.startswith(b'diff --git '):
            sections.append([])
        if sections and raw:
            sections[-1].append(text(raw))
    return sections


def hunks_for(section, record, stats):
    hunks, preamble, hunk = [], [], None
    old, new = 0, 0
    for line in section:
        rx = HUNK.match(line)
        if rx:
            old, new = int(rx[1]), int(rx[3]); hunk = dict(header=line, old_start=old, old_count=int(rx[2] or 1),
                                                          new_start=new, new_count=int(rx[4] or 1), lines=[])
            hunks.append(hunk)
        elif hunk is None:
            preamble.append(line)
        else:
            lead, payload = line[:1], line[1:]
            require(lead in ('+', '-', ' ', '\\'), f'{record["path"]}: unrecognised Git hunk line {line!r}')
            tag = {'+':'add','-':'delete',' ':'context','\\':'note'}[lead]
            old_n = old if lead in (' ', '-') else None
            new_n = new if lead in (' ', '+') else None
            hunk['lines'].append(dict(kind=tag, text=payload if lead != '\\' else line, old_line=old_n, new_line=new_n))
            old += old_n is not None
            new += new_n is not None
    if not hunks:
        require(stats in ((0, 0), (None, None)), f'{record["path"]}: missing text hunks for {stats}')
        # Git metadata-only diff, not fabricated source (renames, binary, mode change).
        return [dict(header='Git: метаданные файла', old_start=None, old_count=0, new_start=None, new_count=0,
                     lines=[dict(kind='note',text=l,old_line=None,new_line=None) for l in preamble])], 'metadata_only'
    for h in hunks:
        require(h['old_count'] == sum(l['old_line'] is not None for l in h['lines']) and
                h['new_count'] == sum(l['new_line'] is not None for l in h['lines']), f'{record["path"]}: hunk range/count mismatch')
    calculated = tuple(sum(l['kind'] == k for h in hunks for l in h['lines']) for k in ('add', 'delete'))
    require(calculated == stats, f'{record["path"]}: hunk accounting {calculated} != numstat {stats}')
    return hunks, 'text'


# Source context is lexical (without expanding #if/projection of both targets),
# not a Roslyn compilation or proof of behavior. Unknown lines belong to <file>.
STRINGS_AND_COMMENTS = re.compile(r'//[^\n]*|/\*[\s\S]*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'')
DECL_TYPE = re.compile(r'\b(?:record\s+(?:class\s+|struct\s+)?|class\s+|struct\s+|enum\s+|interface\s+|technique\s+)([A-Za-z_]\w*)\b')
MODIFIERS = set('public private internal protected unsafe static abstract async extern virtual override sealed readonly partial ref volatile const required precise inline'.split())
METHOD = re.compile(r'(?m)^[ \t]*(?P<head>[A-Za-z_][-\w.<>,?\[\] \t]*?)[ \t]*(?P<args>\()')
MEMBER = re.compile(r'(?m)^[ \t]*(?P<head>[A-Za-z_][-\w.<>,?\[\] \t]*?)[ \t]*(?P<op>=>|[=;{])')
KEYWORDS = set('if else for foreach do return throw new using while switch catch lock fixed checked unchecked when where break continue yield nameof typeof await case get set is not else default class struct enum record interface namespace'.split())


def declaration(head):
    head = head.rstrip()
    if head.endswith('>'):
        depth = 1
        for i in range(len(head)-2, -1, -1):
            depth += (head[i] == '>') - (head[i] == '<')
            if depth == 0:
                head = head[:i].rstrip()
                break
    match = re.search(r'([A-Za-z_]\w*)$',head)
    if not match:
        return '', []
    return match[1], head[:match.start()].split()


def c_scopes(src):
    blank = lambda m: ''.join('\n' if c == '\n' else ' ' for c in m[0])
    clean = re.sub(r'(?m)^[ \t]*#[^\n]*', blank, STRINGS_AND_COMMENTS.sub(blank, src))
    pairs = {}; stack = []
    for m in re.finditer(r'[{}()\[\]]', clean):
        ch = m[0]
        if ch in '({[':
            stack.append((m.start(),ch))
        elif stack and '({['[')}]'.index(ch)] == stack[-1][1]:
            pairs[stack.pop()[0]] = m.start()
    ranges = []
    for m in DECL_TYPE.finditer(clean):
        stop = re.search(r'[;{]', clean[m.end():])
        if stop:
            at = m.end()+stop.start(); ranges.append((m.start(), pairs.get(at, at), m[1], 'type'))
    owners = ranges[:]
    for m in METHOD.finditer(clean):
        name, prefix = declaration(m['head'])
        if not name or not prefix or name in KEYWORDS or any(x in KEYWORDS for x in prefix):
            continue
        at = pairs.get(m.start('args'))
        if at is None:
            continue
        suffix = re.match(r'\s*(?::\s*[A-Za-z_]\w*(?:\([^;{}]*?\))?\s*|where\s+[^;{=]+\s*)?(=>|[;{])', clean[at+1:])
        if suffix:
            body = at+1+suffix.start(1)
            if suffix[1] == '{':
                end = pairs.get(body, body)
            elif suffix[1] == '=>':
                end = expr_end(clean, pairs, body+2)
            else:
                end = body
            ranges.append((m.start('head'), end, name, 'method'))
    for m in MEMBER.finditer(clean):
        name, prefix = declaration(m['head'])
        if not name or not prefix or prefix[0] not in MODIFIERS or any(x in KEYWORDS for x in prefix):
            continue
        at = m.start('op')
        if m['op'] == '{':
            end = pairs.get(at, at)
        else:
            end = expr_end(clean,pairs,at if m['op'] == ';' else m.end())
        ranges.append((m.start('head'), end, name, 'member'))
    locators = []
    for a,b,name,kind in ranges:
        parents = [n for s,e,n,k in sorted(owners,key=lambda x:(x[0],-x[1])) if s<a<=b<=e]
        locators.append((clean.count('\n',0,a)+1,clean.count('\n',0,b)+1,'.'.join([*parents,name]),kind))
    return locators


def expr_end(mask, pairs, start):
    i = start
    while i < len(mask):
        at = re.search(r'[;({\[}]', mask[i:])
        if not at:
            return i
        p = i+at.start()
        if at[0] in ';}':
            return p
        i = pairs.get(p,p)+1
    return start


def python_scopes(src):
    out = []
    def visit(node, parent):
        for n in ast.iter_child_nodes(node):
            if isinstance(n, (ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
                name = '.'.join([*parent,n.name]); lines = [n.lineno,*[d.lineno for d in n.decorator_list]]
                out.append((min(lines),n.end_lineno,name,'type' if isinstance(n,ast.ClassDef) else 'method'))
                visit(n,[*parent,n.name])
            elif isinstance(n, (ast.Assign,ast.AnnAssign)) and not parent:
                targets = n.targets if isinstance(n,ast.Assign) else [n.target]
                names = [t.id for t in targets if isinstance(t,ast.Name)]
                if names:
                    out.append((n.lineno,n.end_lineno,', '.join(names),'binding'))
            else:
                visit(n,parent)
    try:
        visit(ast.parse(src),[])
    except (SyntaxError, ValueError):
        return []
    return out


def heading_scopes(src, regex, decorator, trim_close=False):
    scopes, marks = [], []
    all_lines = src.split('\n')
    for j,line in enumerate(all_lines,1):
        m=regex.match(line)
        if m:
            level, name = decorator(m)
            while marks and marks[-1][0] >= level:
                _,start,key = marks.pop(); scopes.append((start,j-1,key,'section'))
            marks.append((level,j,'.'.join([*[s[2].rsplit('.',1)[-1] for s in marks],name])))
        elif trim_close and line.lstrip().startswith(('}',']')):
            indent = len(line)-len(line.lstrip())
            while marks and marks[-1][0] > indent:
                _,start,key=marks.pop(); scopes.append((start,j,key,'section'))
    for _,start,key in marks:
        scopes.append((start,len(all_lines),key,'section'))
    return scopes


def xml_scopes(src):
    parser = ParserCreate(); stack = []; out = []
    def start(name, attrs):
        selector = next((attrs[k] for k in ('Include','Update','Name','Condition','file','assemblypath') if k in attrs), '')
        name += f' [{selector}]' if selector else ''
        stack.append((parser.CurrentLineNumber,name))
    def end(_):
        start_line,name = stack.pop()
        out.append((start_line,parser.CurrentLineNumber,'.'.join([*[n for _,n in stack],name]),'element'))
    parser.StartElementHandler = start; parser.EndElementHandler = end
    try:
        parser.Parse(src,True)
    except Exception:
        return []
    return out


def locator(path, src):
    ext = PurePosixPath(path).suffix.lower()
    if ext in ('.cs','.fx','.hlsl'):
        ranges = c_scopes(src)
    elif ext == '.py':
        ranges = python_scopes(src)
    elif ext == '.md':
        ranges = heading_scopes(src,re.compile(r'^(#{1,6})\s+(.+)$'),lambda m:(len(m[1]),m[2].strip()))
    elif ext == '.json':
        ranges = heading_scopes(src,re.compile(r'^( *)"((?:\\.|[^"\\])+?)"\s*:'),lambda m:(len(m[1]),m[2]),True)
    elif ext in ('.csproj','.xml','.proj','.props','.targets'):
        ranges = xml_scopes(src)
    else:
        ranges = []
    names = [('<file>', 'file-scope')]*(src.count('\n')+2)
    # Broadest first, so nested types, members and sections replace outer scope.
    for a,b,name,kind in sorted(ranges, key=lambda x:(-(x[1]-x[0]),x[0],x[2])):
        names[a:b+1] = [(name,kind)]*(b-a+1)
    return names


def symbol_ledger(g, record, hunks):
    by_symbol = {}
    for side, sidepath, blob in [('old',record['old_path'],record['old_blob']),('new',record['new_path'],record['new_blob'])]:
        if sidepath is None:
            continue
        src = text(g.blob(blob)); raw_lines = src.split('\n'); where = locator(sidepath,src)
        for h in hunks:
            lno = f'{side}_line'
            for row in h['lines']:
                n = row[lno]
                if n is None:
                    continue
                raw = raw_lines[n-1] if 1 <= n <= len(raw_lines) else None
                require(raw == row['text'], f'{record["path"]}:{n}: hunk does not match pinned {side} blob')
                if row['kind'] in ('delete','add'):
                    name,kind = where[n]
                    entry = by_symbol.setdefault((name,kind),dict(name=name,kind=kind,old=[],new=[]))
                    seq = entry[side]
                    if seq and seq[-1][1] == n-1:
                        seq[-1][1] = n
                    else:
                        seq.append([n,n])
    ledger = list(by_symbol.values())
    for side, stat in [('old','deletions'),('new','additions')]:
        claimed = sum(b-a+1 for e in ledger for a,b in e[side])
        require(claimed == record[stat], f'{record["path"]}: {side} ledger lost a line')
    return sorted(ledger,key=lambda e:(e['name'],e['kind']))


def describe(p, status, target_paths):
    n = PurePosixPath(p).name
    if SENSITIVE_PATH.search(p):
        return ('other','architecture','Путь учтён как метаданные Git.', 'Содержимое не публикуется.', [], 'metadata')
    if p.startswith('tests/'):
        project = p.split('/')[1]; previous,new,bug = TEST_NOTES.get(project, (
            'Предыдущий объём теста определяется указанными удалёнными строками.',
            'Изменение воспроизводимо из закреплённого Git diff.', 'architecture'))
        if n == '.gitignore':
            new = 'Исключены локальные bin/obj или вывод тестов; это правило репозитория, не изменение алгоритма.'
        elif n.endswith(('.csproj','.proj')) and not (project == 'Vostok.MapScope.Api'):
            new = 'Сборка/ссылки проекта: '+new
        elif n.endswith('.md'):
            new = 'Документированы запуск и предел доказательства: '+new
        related=[p] if p in target_paths else []
        return ('tests',bug,previous,new,related,'reviewed family' if project in TEST_NOTES else 'git context')
    if p in DOC_NOTES or p.startswith('docs/') or n == 'AGENTS.md':
        group='docs'
    elif n.startswith(('Inspector','VisualEvidence','GpuPipelineProbe','InEngineDiagHost')) or '/Contracts/' in p:
        group='inspector'
    elif '/Vehicles/' in p:
        group='truck'
    elif n in ('WeatherClient.cs','WeatherScenePipeline.cs','WeatherBackdropContract.cs') or '/Core/' in p and n != 'VisualSettings.cs':
        group='architecture'
    elif 'Snow' in n and n != 'SnowBloomBridge.cs' or p.startswith('Source/Shared/Weather/') or n in ('weather.fx','WeatherPainter.cs','VostokFootDebris.cs','VostokWeatherWake.cs'):
        group='snow'
    elif p.startswith('Shaders/') or '/Weather/' in p or '/Rendering/' in p or n == 'VisualSettings.cs':
        group='lighting'
    else:
        group='architecture'
    notes=DOC_NOTES.get(p) or SOURCE_NOTES.get(n)
    if notes is None:
        notes = ('У этого пути нет отдельной ручной аннотации; исходные строки сохранены.',
                 'Точный эффект изменения проверяется по Git-hunks и контексту соответствующей версии.')
    prev,new=notes
    if status=='Added':
        prev='Пути в main не было. '+prev
    elif status=='Deleted':
        new='Путь удалён. '+new
    elif status=='Renamed':
        new='Сохранено сопоставление прежнего и нового путей. '+new
    tests=[t for t in TEST_LINKS.get(group,[]) if t in target_paths]
    return group,BUG.get(group,'architecture'),prev,new,tests,'reviewed diff' if (p in DOC_NOTES or n in SOURCE_NOTES) else 'git context'


def all_aliases(rows):
    return {p for _,a,b in rows.values() for p in (a,b) if p is not None}


def manifest(g, main, base, after, tree):
    statuses=status_rows(g,main,tree)
    prior=status_rows(g,main,base); next_=status_rows(g,base,tree)
    aliases_a,aliases_b=all_aliases(prior),all_aliases(next_)
    expected={text(p) for p in zfields(g.diff(main,tree,'--name-only','-z'))}
    require(expected == set(statuses), 'git name-only and name-status disagree')
    stats=nums(g,main,tree); records=raw_rows(g,main,tree)
    sections=hunk_sections(g.diff(main,tree,'--patch','--full-index','--src-prefix=a/','--dst-prefix=b/','-U3'))
    require(len(sections)==len(expected)==len(records)==len(stats), 'name/status/numstat/patch path-count mismatch')
    target_paths=g.paths(tree,'tests')
    files=[]; used=set(); redacted=0
    for r,section in zip(records,sections):
        p=r['path']; flag=(r['status_code'],r['old_path'],r['new_path'])
        require(p not in used and statuses.get(p)==flag,f'duplicate or invalid Git raw status for {p}')
        require(p in stats and not p.startswith(('docs/change-visualization/','tools/verify_report_coverage.py')),
                f'{p}: pin the production commit rather than counting the atlas as its own input')
        used.add(p)
        idx=next((x for x in section[1:] if x.startswith('index ')),None)
        if idx is not None:
            require(idx.split()[1] == f'{r["old_blob"]}..{r["new_blob"]}',f'Git patch/raw object mismatch: {p}')
        a=(p in aliases_a or r['old_path'] in aliases_a)
        b=(p in aliases_b or r['old_path'] in aliases_b)
        require(a or b,f'changed path belongs to neither phase: {p}')
        r.update(stage=BOTH if a and b else PHASE_A if a else PHASE_B, additions=stats[p][0], deletions=stats[p][1])
        group,bug,before,after_note,tests,provenance=describe(p,r['status'],target_paths)
        r.update(subsystem=group,linked_global_bug=bug,old_hack_or_bug=before,new_technology_or_fix=after_note,
                 linked_tests=tests,summary_evidence=provenance)
        if SENSITIVE_PATH.search(p) or (r['old_path'] is not None and SENSITIVE_PATH.search(r['old_path'])):
            r.update(subsystem='other', linked_global_bug='architecture', old_hack_or_bug='Учтён путь Git.',
                     new_technology_or_fix='Только метаданные, без технических деталей.', linked_tests=[], summary_evidence='metadata')
            line='Только нейтральные метаданные: статус, путь, режимы, SHA и numstat.'
            hunks=[dict(header='Git: метаданные',old_start=None,old_count=0,new_start=None,new_count=0,
                        lines=[dict(kind='note',text=line,old_line=None,new_line=None)])]
            mode='redacted'; redacted+=1
        else:
            hunks,mode=hunks_for(section,r,stats[p])
        ledger=symbol_ledger(g,r,hunks) if mode=='text' else []
        r.update(content_mode=mode,diff_hunks=hunks,symbol_ledger=ledger,
                 changed_symbols=list(dict.fromkeys(e['name'] for e in ledger)) or ['<metadata>'])
        files.append(r)
    require(used==expected,'path coverage is not exactly git diff --name-only')
    files.sort(key=lambda r:r['path'])
    summary=Counter(r['stage'] for r in files)
    totals=Counter(r['content_mode'] for r in files)
    all_net_aliases=all_aliases(statuses)
    return dict(schema_version=1,main_sha=main,rework_base_sha=base,after_sha=after,after_tree=tree,preliminary=after is None,
                coverage=dict(covered=len(files),total=len(expected),percent=100.0,final=after is not None,redacted=redacted,
                              git_name_status=True,git_numstat=True,git_text_lines=True,
                              stage_counts=dict(summary),content_counts=dict(totals),
                              additions=sum(r['additions'] or 0 for r in files),deletions=sum(r['deletions'] or 0 for r in files),
                              note='File and line coverage of named Git objects; not game/runtime verification.'),
                phase_path_counts={PHASE_A:len(prior),PHASE_B:len(next_)},
                phase_only_paths_not_in_net_diff=sorted((aliases_a|aliases_b)-all_net_aliases),
                symbol_ledger_method='Lexical scope/heading/element with explicit <file> fallback. Every changed text line is range-accounted; no semantic-coverage claim.',
                source='git diff --find-renames=50% --unified=3; immutable pinned object IDs and 0 content external dependencies',files=files)


def strict_json(raw, ref):
    def fail(value):
        raise ValueError(f'{ref} contains non-JSON {value}')
    return json.loads(raw,parse_constant=fail)


def sha(raw):
    return hashlib.sha256(raw).hexdigest()


def production_digest(g,tree,roots):
    entries=[]
    for row in zfields(g.run('ls-tree','-r','--full-tree','-z',tree,'--',*roots)):
        info,path=row.split(b'\t',1)
        mode,kind,oid=text(info).split(); fn=text(path)
        if kind!='blob' or mode=='120000' or set(PurePosixPath(fn).parts)&{'bin','obj','__pycache__','.git'}:
            continue
        if PurePosixPath(fn).suffix.lower() in {'.cs','.csproj','.proj','.py','.fx'}:
            entries.append((fn,oid))
    # Batch Git object reads avoids one process per production source file.
    unique=list(dict.fromkeys(oid for _,oid in entries)); digests={}
    if unique:
        p=subprocess.run(['git','-C',str(g.path),'cat-file','--batch'],input=('\n'.join(unique)+'\n').encode(),
                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=dict(os.environ,GIT_NO_REPLACE_OBJECTS='1'))
        require(p.returncode==0,text(p.stderr)); data=p.stdout; off=0
        for oid in unique:
            eol=data.find(b'\n',off); header=text(data[off:eol]).split(); require(len(header)==3 and header[:2]==[oid,'blob'],f'invalid batch blob {oid}')
            start=eol+1; end=start+int(header[2]); require(data[end:end+1]==b'\n',f'bad blob byte length {oid}')
            digests[oid]=sha(data[start:end]); off=end+1
        require(off==len(data),'unexpected cat-file --batch suffix')
    joined=''.join(f'{digests[oid]}  {name}\n' for name,oid in sorted(entries))
    return {'files':len(entries),'sha256':sha(joined.encode())}


def pick(src,pattern):
    return re.search(pattern,src,re.MULTILINE)


def numeric(v):
    v = v.strip()
    v = re.sub(r'([\d.])[fFdD]\b',r'\1',v)
    try:
        tree = ast.parse(v,mode='eval').body
    except SyntaxError:
        return None
    def parse(n):
        if isinstance(n,ast.Constant) and type(n.value) in (float,int):
            return n.value
        if isinstance(n,ast.UnaryOp) and isinstance(n.op,(ast.UAdd,ast.USub)):
            return parse(n.operand)*(-1 if isinstance(n.op,ast.USub) else 1)
        if isinstance(n,ast.BinOp) and isinstance(n.op,(ast.Div,ast.Mult,ast.Add,ast.Sub)):
            a,b=parse(n.left),parse(n.right)
            if isinstance(n.op,ast.Div): return a/b
            if isinstance(n.op,ast.Mult): return a*b
            if isinstance(n.op,ast.Add): return a+b
            return a-b
        raise ValueError('not a numeric source expression')
    try:
        val=parse(tree)
        return val if math.isfinite(val) else None
    except (ValueError,TypeError,ZeroDivisionError,OverflowError):
        return None


EXP=r'([+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?[fFdD]?)'


def constants(g,rev):
    bucket={i:{'provenance':'exact C#/HLSL source constants (not runtime calibration)','source':{},'sources':[]} for i in ('lighting','snow','truck')}
    read={}
    def put(group,path,pattern,maps):
        if path not in read:
            blob=g.read(rev,path); read[path]=text(blob) if blob is not None else ''
        src=read[path]; m=pick(src,pattern)
        if m is None:
            return
        for key,selector in maps.items():
            value=selector(m) if callable(selector) else numeric(m[selector])
            if value is not None:
                group[key]=value
                group['source'][key]={'path':path,'line':1+src.count('\n',0,m.start()),'expression':m[0].strip()}
        if path not in group['sources']:
            group['sources'].append(path)
    light,snow,truck=(bucket[k] for k in ('lighting','snow','truck'))
    painter='Source/Client/Weather/WeatherPainter.cs'; sky='Source/Client/Weather/SkyLightRenderer.cs'; weather='Source/Shared/Weather/SnowVolume.cs'
    put(light,painter,r'const float LightMapGain\s*=\s*([^;]+);',{'native_light_gain':1})
    put(light,sky,r'Parameters\["DisplayRange"\].SetValue\(new Vector2\('+EXP+r'\s*(\*\s*neutral)?\s*,\s*'+EXP+r'\s*(\*\s*neutral)?\)\)',
        {'identity_knee':lambda m:numeric(m[1])/(light['native_light_gain'] if m[2] else 1),
         'headroom_ceiling':lambda m:numeric(m[3])/(light['native_light_gain'] if m[4] else 1)})
    put(light,'Source/Client/Core/VisualSettings.cs',r'RegFloat\(settings,\s*"supplementalLightEV",\s*'+EXP+r',\s*'+EXP+r',\s*'+EXP,
        {'ev_default':1,'ev_min':2,'ev_max':3})
    put(light,'Shaders/skylight.fx',r'dot\(energy,\s*float3\('+EXP+r',\s*'+EXP+r',\s*'+EXP+r'\)\)',
        {'luma_coefficients':lambda m:[numeric(m[i]) for i in (1,2,3)]})
    put(light,painter,r'ForegroundAirMetres\s*=\s*'+EXP+r'\s*,\s*ActionAirMetres\s*=\s*'+EXP,
        {'front_air_depth_m':1,'action_air_depth_m':2})
    shader=read.get('Shaders/skylight.fx','')
    light['resolve_family']='power_headroom_EV' if 'ExposureEV;' in shader else 'native_clear_recode' if 'NativeClear;' in shader else 'bounded_optional_amplitude'
    put(snow,weather,r'const double Tick\s*=\s*([^;]+);',{'fixed_dt_seconds':1})
    put(snow,weather,r'const float Shutter\s*=\s*([^;]+);',{'shutter_seconds':1})
    put(snow,weather,r'const int Side\s*=\s*([^;]+);',{'wind_tile_side':1})
    put(snow,weather,r'CoarseHz\s*=\s*'+EXP+r',\s*FineHz\s*=\s*'+EXP,{'coarse_hz':1,'fine_hz':2})
    put(snow,weather,r'ColumnTransport\s*=\s*'+EXP+r',\s*SurfaceTransport\s*=\s*'+EXP,{'column_transport':1,'surface_transport':2})
    for name,i in [('far',1),('mid',0),('near',3)]:
        put(snow,weather,rf'new Plane\(seed,\s*{i},[^,]+,[^,]+,\s*'+EXP, {name+'_parallax':1})
    snow['parallax']={x:snow[x+'_parallax'] for x in ('far','mid','near') if x+'_parallax' in snow}
    put(snow,weather,r'Width0\s*=\s*'+EXP+r',\s*Height0\s*=\s*'+EXP,{'lattice_width_m':1,'lattice_height_m':2})
    volume=read.get(weather,'')
    snow['transport_family']='world_label_lattice' if 'StableId = Identity' in volume else 'camera_coupled_bands'
    put(truck,'Source/Shared/Vehicles/BOV/Core/WheelDriveline.cs',r'const int Axles\s*=\s*(\d+)',{'axles':1})
    ride='Source/Client/Vehicles/BOV/Presentation/TruckRideLead.cs'; susp='Source/Shared/Vehicles/BOV/Physics/WheelSupportSolver.cs'
    put(truck,ride,r'new Vector2\('+EXP+r'\s*\*\s*velocityMps.X,\s*'+EXP+r'\s*\*\s*velocityMps.Y\)',
        {'guide_time':1,'guide_time_vertical':2})
    put(truck,ride,r'Bounds = Vector2.Min\(boundsMetres, new Vector2\('+EXP+r',\s*'+EXP+r'\)\)',
        {'lead_limit_m':1,'lead_limit_vertical_m':2})
    put(truck,ride,r'const float omega\s*=\s*'+EXP,{'camera_response_s_inv':1})
    put(truck,susp,r'pass\s*<\s*(\d+)\s*;',{'support_solver_passes':1})
    return bucket


def adjacent_capture(g,after,canonical,raw):
    d=strict_json(raw,'adjacent snow rows')
    require(after and d.get('schema')=='vostok.atlas.snow-adjacent/1' and d.get('after_sha')==after,
            'supplemental snow capture does not identify this exact AFTER commit')
    require(canonical and canonical.get('snow_after',{}).get('continuous'),
            'adjacent capture needs canonical continuous summary in this commit')
    continuous=canonical['snow_after']['continuous']; rows=d.get('adjacent_frames') or []
    require(d.get('seed')==continuous['seed'] and d.get('ticks')==continuous['ticks'] and
            [r.get('tick') for r in rows]==list(range(1,continuous['ticks'])) and
            sum(r['compared'] for r in rows)==continuous['matched_adjacent'], 'adjacent snow rows do not reconcile to canonical experiment')
    valid=[r for r in rows if r['compared']>0]
    nulls=[r for r in rows if r['compared']==0]
    metrics=('frame_max_world_m','frame_max_pair_bound_m','max_pair_ratio')
    require(all(r['compared']>=0 and all(r[k]>=0 and math.isfinite(r[k]) for k in metrics) for r in valid) and
            all(all(r[k] is None for k in metrics) for r in nulls), 'adjacent capture uses invalid or fictitious comparison')
    require(max(r['frame_max_world_m'] for r in valid)==continuous['max_adjacent_world_delta_m'] and
            max(r['max_pair_ratio'] for r in valid)==continuous['max_measured_delta_over_per_pair_bound'] and
            max(r['max_pair_ratio'] for r in valid)<=1.0, 'adjacent capture maxima disagree with canonical experiment/bound')
    require(sum(r['births'] for r in rows)==continuous['births_after_first_frame'] and
            sum(r['deaths'] for r in rows)==continuous['deaths'], 'adjacent capture counts disagree with canonical sweep')
    require(sum(r['event_kind']=='camera_cut' for r in rows)==continuous['view_cuts'] and
            all(r in nulls for r in rows if r['event_kind']=='camera_cut'), 'camera cuts must retain null metrics and no matches')
    source=d.get('source_blobs') or {}
    require(source and 'Weather/SnowVolume.cs' in source, 'missing pinned snow source')
    for path, oid in source.items():
        require(re.fullmatch(r'(?:Core|Weather)/[A-Za-z0-9_]+\.cs',path), 'unexpected adjacent capture source path')
        actual=text(g.run('rev-parse','--verify','--end-of-options',f'{after}:Source/Shared/{path}')).strip()
        require(actual==oid,f'adjacent capture has wrong source blob: {path}')
    actual=text(g.run('rev-parse','--verify','--end-of-options',f'{after}:tests/Vostok.SnowContinuity/Movement.cs')).strip()
    require(actual==d.get('fixture_blob'),'adjacent capture has wrong instrumentation fixture')
    require(d.get('instrumentation_unified_diff','').startswith('--- a/tests/Vostok.SnowContinuity/Movement.cs'),
            'extra instrumentation diff not documented')
    return {'status':'separate_instrumented_offline_fixture','sha256':sha(raw),'rows':len(rows),'paired_samples':sum(r['compared'] for r in rows),
            'source_blobs_verified':len(source),'json':raw.decode('utf-8')}


def existing_adjacent(data_dir,after):
    fp=data_dir/'telemetry_bundle.js'
    if not fp.is_file() or after is None:
        return None
    with fp.open('r',encoding='ascii') as f:
        first=f.readline().strip()
    prefix='window.VOSTOK_TELEMETRY = '
    require(first.startswith(prefix) and first.endswith(';'),'cannot read embedded supplemental capture: invalid data script')
    t=strict_json(first[len(prefix):-1],'telemetry JS assignment')
    extra=t.get('supplemental_snow_adjacent')
    if extra is None:
        return None
    require(t.get('after_sha')==after,'embedded adjacent capture is stale (supply a matching --snow-adjacent or use new output directory)')
    raw=extra['json'].encode('utf-8')
    require(sha(raw)==extra.get('sha256'),'embedded adjacent capture byte SHA mismatch')
    return raw


def telemetry(g,manifest,preview,adjacent=None):
    main,base,after,tree=(manifest[k] for k in ('main_sha','rework_base_sha','after_sha','after_tree'))
    docs={}; hashes={}
    for p in sorted(g.paths(tree,'docs/telemetry')):
        if p.endswith('.json') and not SENSITIVE_PATH.search(p):
            raw=g.read(tree,p); require(raw is not None,f'missing telemetry blob {p}')
            docs[p]=strict_json(raw,p); hashes[p]=sha(raw)
    texts={p:text(raw) for p in ('AGENTS.md','docs/AI_POSTMORTEM.md','docs/ARCHITECTURE_CONTRACT.md') if (raw:=g.read(tree,p)) is not None}
    before=docs.get(BEFORE_PATH); after_data=docs.get(AFTER_PATH)
    if before and 'baseline_sha' in before:
        require(before['baseline_sha']==base,'before telemetry belongs to another base')
        require(before.get('tree',g.rev(base,'tree'))==g.rev(base,'tree'),'before baseline tree mismatch')
    verified={}
    if after_data and after_data.get('schema')=='vostok.systemic.after/1':
        require(after_data.get('baseline_sha')==base and after_data.get('baseline_tree')==g.rev(base,'tree'),'after telemetry base mismatch')
        require(after_data.get('frozen_baseline_sha256')==hashes.get(BEFORE_PATH),'after telemetry froze a different baseline JSON')
        require(after_data.get('commands') and all(x.get('exit')==0 for x in after_data['commands']),'after telemetry contains failed/missing commands')
        for field,roots in [('production_input_digest',('Source','Shaders','Content/Vehicles/Shaders')),
                            ('test_input_digest',('tests',))]:
            summary=production_digest(g,tree,roots); declared=after_data.get(field) or {}
            require(all(declared.get(k)==v for k,v in summary.items()), f'{field}: telemetry input digest does not match pinned tree')
            verified[field]=summary
    if preview and after is not None:
        raise ValueError('--preview-telemetry is not allowed in a committed verification')
    if preview:
        preview=Path(preview).read_bytes()
        preview=dict(sha256=sha(preview),status='preview_uncommitted',data=strict_json(preview,'preview telemetry'))
    extra=adjacent_capture(g,after,after_data,adjacent) if adjacent is not None else None
    all_constants={domain:{} for domain in ('lighting','snow','truck')}
    for stage,ref in [('main',main),('baseline',base),('after',tree)]:
        for domain,c in constants(g,ref).items():
            all_constants[domain][stage]=dict(c,ref=after if stage=='after' and after else ref)
    evidence=dict(before={'status':'exact_baseline_offline_and_labelled_history' if before else 'not_available','path':BEFORE_PATH if before else None,
                          'sha256':hashes.get(BEFORE_PATH)},after={'status':('committed_offline_verified_inputs' if verified and after else
                              'tree_only_offline_verified_inputs' if verified else 'committed_data_unverified' if after_data else
                              'preview_uncommitted' if preview else 'not_available'),'path':AFTER_PATH if after_data else None,
                              'sha256':hashes.get(AFTER_PATH),'input_digests':verified},
                  limits=['No live Barotrauma capture or native MGFX release verification is inferred from this atlas.',
                          'main and baseline are distinct. Historical SDR pixels and source constants are not game measurements.',
                          'Series point to unchanged JSON data, not generated simulation output.'],
                  supplemental_snow_adjacent={k:v for k,v in extra.items() if k!='json'} if extra else None)
    return dict(schema_version=1,main_sha=main,rework_base_sha=base,after_sha=after,after_tree=tree,preliminary=after is None,
                before=before,after=after_data,documents=docs,document_sha256=hashes,text_documents=texts,constants=all_constants,
                preview=preview,evidence=evidence,supplemental_snow_adjacent=extra)


def json_js(value):
    # ASCII-safe with additional escaping for HTML-script boundaries. No eval or fetch.
    return json.dumps(value,ensure_ascii=True,allow_nan=False,separators=(',',':')).replace('<','\\u003c').replace('>','\\u003e').replace('&','\\u0026')


def script(name, obj):
    payload={k:v for k,v in obj.items() if k not in ('before','after')} if name=='VOSTOK_TELEMETRY' else obj
    s=f'window.{name} = '+json_js(payload)+';\n'
    if name=='VOSTOK_TELEMETRY':
        # Do not duplicate multi-megabyte datasets; references use the exact
        # parsed committed files exposed in .documents. Preview remains separate.
        s+='''(function(t) {
  t.before = t.documents['docs/telemetry/baseline_before.json'] || null;
  t.after = t.documents['docs/telemetry/after_rework.json'] || null;
  var a = t.after || {};
  t.series = {lighting: a.lighting || null, snow: {before: a.snow_before_projection_only || null,
    after: a.snow_after || null, field: a.weather_field || null,
    adjacent: t.supplemental_snow_adjacent ? JSON.parse(t.supplemental_snow_adjacent.json) : null}, truck: a.truck || null,
    inspector: a.inspector_and_camera || null};
})(window.VOSTOK_TELEMETRY);
'''
    return s.encode('ascii')


def atomic(path,data):
    path.parent.mkdir(parents=True,exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent,delete=False) as f:
        stage=Path(f.name); f.write(data)
    stage.chmod(0o644)
    os.replace(stage,path)


def run():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--repo',type=Path,default=Path('.'))
    p.add_argument('--main',default=MAIN,help='pinned main commit; use main here only when it is the requested ref')
    p.add_argument('--base',default=BASE)
    ref=p.add_mutually_exclusive_group(); ref.add_argument('--after',help='final committed ref (default HEAD)'); ref.add_argument('--tree',help='immutable Git tree for staged preview; does not assert final coverage')
    p.add_argument('--data-dir',type=Path,default=Path('docs/change-visualization/data'))
    p.add_argument('--preview-telemetry',type=Path,help='additional uncommitted JSON; never produces a final receipt')
    p.add_argument('--snow-adjacent',type=Path,help='immutable extra instrumented JSON from the same commit; retained and reverified from stored bytes if omitted')
    p.add_argument('--write',action='store_true',help='regenerate the two JS files under --data-dir, then verify')
    opts=p.parse_args(); g=Git(opts.repo)
    main,base=g.rev(opts.main,'commit'),g.rev(opts.base,'commit')
    after=None if opts.tree else g.rev(opts.after or 'HEAD','commit'); tree=g.rev(opts.tree or after,'tree')
    g.run('merge-base','--is-ancestor',main,base)
    if after:
        g.run('merge-base','--is-ancestor',base,after)
    adj=opts.snow_adjacent.read_bytes() if opts.snow_adjacent else existing_adjacent(opts.data_dir,after)
    m=manifest(g,main,base,after,tree); t=telemetry(g,m,opts.preview_telemetry,adj)
    for key,value in m['coverage']['stage_counts'].items():
        require(key in (PHASE_A,PHASE_B,BOTH) and value>=0,'invalid stage counts')
    for name,data in [('diff_manifest.js',script('VOSTOK_DIFF_MANIFEST',m)),('telemetry_bundle.js',script('VOSTOK_TELEMETRY',t))]:
        fp=opts.data_dir / name
        if opts.write:
            atomic(fp,data)
        require(fp.is_file(),f'missing {fp}; use --write')
        require(fp.read_bytes()==data,f'{fp}: stale or different payload from pinned Git objects (paths, hunks or telemetry)')
    c=m['coverage']; print(f'MAIN_SHA={main}\nREWORK_BASE_SHA={base}\nAFTER_SHA={after or "PRELIMINARY"}\nAFTER_TREE={tree}')
    if after is not None:
        print(f'{c["covered"]} / {c["total"]} файлов main..HEAD = {c["percent"]:.1f}%')
    else:
        print(f'ПРЕДВАРИТЕЛЬНО: {c["covered"]} / {c["total"]} файлов main..staged-tree = {c["percent"]:.1f}% (не финальный HEAD)')
    print(f'Git name-only, name-status, numstat, blobs and hunks: PASS; +{c["additions"]} / -{c["deletions"]}; stages {json.dumps(c["stage_counts"],sort_keys=True)}')
    print(f'Text files {c["content_counts"].get("text",0)}; metadata-only {c["content_counts"].get("metadata_only",0)}; redacted {c["redacted"]}.')
    print(f'Telemetry: {t["evidence"]["after"]["status"]}. No game execution or live validation inferred.')
    if e:=t['evidence'].get('supplemental_snow_adjacent'):
        print(f'Separate adjacent snow capture: {e["rows"]} frames, {e["paired_samples"]} matched pairs, {e["source_blobs_verified"]} source blobs; SHA-256 {e["sha256"]}.')


if __name__=='__main__':
    try:
        run()
    except (ValueError,AssertionError,OSError) as exc:
        print(f'FAIL: {exc}',file=sys.stderr)
        raise SystemExit(1)
