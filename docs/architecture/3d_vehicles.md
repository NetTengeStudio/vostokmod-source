# Техника и фактический состав bovc4310

`Content/Vehicles/Items/C4310.xml` и `Content/Vehicles/Data/VehicleDefinitions.xml`
связывают prefab `bovc4310` с геометрией `c4310`.
В `Content/Vehicles/Items/Authored/c4310/` лежат три бинарных BVO3 v1.
Дерева узлов glTF, имён объектов, .glb, .obj и .blend в этом каталоге нет.
Контракт задан в `Source/Shared/Vehicles/BOV/Core/VehicleMeshContract.cs:8–86`.
Заголовок LE содержит 0x334F5642, версию и число частей (Int32).
Часть хранит длину и UTF-8 имя текстуры, Kind, Index, pivot XYZ, alpha и число вершин.
Далее идут треугольники по 36 байт на вершину (XYZ, normal, UV, occlusion).

## Разбор до EOF, 13 декабря 2026

Порядок и ключи одинаковы для model / model_lod / wreck (.bovmesh).
Всего вершин 179178 / 116958 / 116937. Каждая строка ниже соответствует части.
Имена текстур сокращены до основы без `.png`.

| № | Kind[Index] | Текстура | Вершин model |
|---|---|---|---:|
|0|Hull[-1]|trucks_c4310__d|102552|
|1|Hatch[0]|trucks_c4310__d|555|
|2|Hatch[1]|trucks_c4310__d|549|
|3|Hull[-1]|trucks_c4310_glass__d_a|60|
|4|Hatch[1]|trucks_c4310_glass__d_a|12|
|5|Hatch[0]|trucks_c4310_glass__d_a|12|
|6|Hull[-1]|env_shaft__d|4848|
|7|RoadWheel[0]|trucks_kamaz_wheel_offroad__d_a|8175|
|8|RoadWheel[0]|trucks_kamaz_wheel_offroad__d_a|8169|
|9|RoadWheel[1]|trucks_kamaz_wheel_offroad__d_a|8172|
|10|RoadWheel[1]|trucks_kamaz_wheel_offroad__d_a|8163|
|11|RoadWheel[2]|trucks_kamaz_wheel_offroad__d_a|8160|
|12|RoadWheel[2]|trucks_kamaz_wheel_offroad__d_a|8151|
|13|Hull[-1]|trucks_ural_exhaust__d|2973|
|14|Hull[-1]|trucks_kamaz_wheel_offroad__d_a|7098|
|15|Hull[-1]|trucks_kraz_utility__d|10884|
|16|Hull[-1]|trucks_kamaz6520_glass__d_a|246|
|17|Hatch[2]|trucks_kraz_utility__d|108|
|18|Hatch[2]|@solid|36|
|19|Hull[-1]|@solid|36|
|20|Hatch[3]|trucks_kraz_utility__d|147|
|21|Hatch[3]|@solid|36|
|22|Hull[-1]|@solid|36|

## Путь кадра

В `Source/Client/Vehicles/BOV/Presentation/` смотри `VehicleMeshRenderer.cs`.
Prepare → PrewarmRound при roundWarmPending → RenderCandidate → Draw готовой текстуры.
PrepareModelCpu читает части, UploadPreparedModel загружает GPU-буферы.
VehicleMeshPose.cs задаёт трансформации, VehicleMeshLighting.cs берёт RT из ShadowPool.
`Content/Vehicles/Shaders/vehicle_surface.fx` содержит Depth и Surface, нормали, свет и снег.
Готовая текстура модели проходит через SpriteBatch. Рисовать на ней детали запрещено.
Отдельных ключей дворников и антенн нет. Для движения нужна выделенная геометрия.
Blender 5.2 установлен в `C:\Program Files\Blender Foundation\Blender 5.2\blender.exe`.
В Python 3.12 и 3.14 нет trimesh, pygltflib и отдельного bpy. В Blender доступен свой Python.
Для обмена нужен импортёр/экспортёр BVO3 с проверкой pivot, индексов, UV и всех LOD.
