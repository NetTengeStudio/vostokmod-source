# Рэгдолл и удерживаемые предметы

Локальный исходник игры находится в `C:\Users\Admin\Documents\Barotrauma\Barotrauma\BarotraumaShared\SharedSource`.
Перед новым Harmony-патчем сверяй сигнатуры с установленными сборками.
В этом дереве этап «Ragdoll.Update» реализован как UpdateAll → UpdateRagdoll.

## Один обычный тик GameScreen.Update

1. `Screens/GameScreen.cs:206–219` вызывает Character.UpdateAll и StatusEffect.UpdateAll.
2. Строки 275–277 вызывают MapEntity.UpdateAll, затем для активных предметов
   `Map/MapEntity.cs:734` → `Items/Item.cs:2941–2945` → Update или UpdateBroken компонента.
3. `Items/Components/Holdable/Holdable.cs:1671–1735` выбирает хват или прицеливание.
   HoldItem в `Characters/Animation/AnimController.cs:587–593` записывает параметры
   в queuedHoldParams по ключу item. Несколько записей одного предмета замещают друг друга.
4. `GameScreen.cs:285` → `Characters/Character.cs:3674` → UpdateAnimations
   → UpdateTemporaryAnimations, UpdateAnim, CheckRopeState. У гуманоида свой IK.
   Выключенные и замороженные персонажи пропускаются.
5. Строки 288–290 → `Characters/Animation/Ragdoll.cs:1171–1176,1395–1562`.
   UpdateAll вызывает UpdateRagdoll(deltaTime, cam), внутри цикла вызывается Limb.Update.
6. Затем обновляются субмарины, World.Step решает физические связи (строка 313).
7. Строка 323 → Character.UpdateAnimAllAfterPhysicsStep →
   AnimController.UpdateAnimationsAfterPhysicsStep (258–268). Проверяется владелец.
   DoHoldItem сбрасывает динамику, вызывает item.SetTransform (716–746),
   при выполнении условий задаёт HandIK (772–793). Очередь очищается.

## Где измерять

Ранняя поза может измениться при UpdateAnim, решении связей и поздней обработке хвата.
Снимай данные после пункта 7 в том же тике. Постфикс UpdateRagdoll для этого слишком ранний.
`Characters/Limb.cs:509–532` переводит SimPosition в display units и прибавляет
позицию субмарины в WorldPosition. Не прибавляй её дважды.
Преобразуй обе рукояти по конечной матрице предмета с масштабом и направлением.
Сравни мировые точки хвата с кистями, вычисли пересечение отрезка черенка с торсом.
Пиши максимум ошибки, номер тика, сторону, состояние и кадр. Проверь обе ориентации,
смену позы и сетевую реплику. Для картинки учитывай интерполяцию отдельно от физики.
