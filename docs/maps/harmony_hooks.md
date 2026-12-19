# All Harmony Hooks in VostokMod (auto-generated)

Total extracted entries: **246**

| Target Type | Target Method | Kind | Patch Location |
| --- | --- | --- | --- |
| `(manual)` | `( AccessTools.Method(typeof(CharacterInfo), method), prefix: ModuleHost.Bind(typeof(CharacterCornerP` | `Prefix` | `Source/Client/Core/CharacterCornerPresentation.cs:18` |
| `(manual)` | `( AccessTools.PropertyGetter(typeof(Item), nameof(Item.InteractionRect)), postfix: new HarmonyMethod` | `Postfix` | `Source/Shared/Vehicles/BOV/Physics/VehicleInteractionGeometry.cs:11` |
| `(manual)` | `( AccessTools.PropertySetter(typeof(Ragdoll), nameof(Ragdoll.ColliderIndex)), prefix: new HarmonyMet` | `Prefix+Postfix` | `Source/Shared/Vehicles/BOV/Physics/VehiclePostureCollision.cs:16` |
| `(manual)` | `( create, prefix: ModuleHost.Bind(typeof(PeopleHost), nameof(CreatePrefix)), postfix: ModuleHost.Bin` | `Prefix+Postfix` | `Source/Server/People/PeopleHost.cs:97` |
| `(manual)` | `( method, prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(DrawHaloPrefix)))` | `Prefix` | `Source/Client/Core/VanillaWorldHighlights.cs:50` |
| `(manual)` | `( renderLightMap, transpiler: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(RenderLightMapT` | `Transpiler` | `Source/Client/Core/VanillaWorldHighlights.cs:30` |
| `(manual)` | `( spriteSheetDraw, prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(FocusIndicatorPref` | `Prefix` | `Source/Client/Core/VanillaWorldHighlights.cs:43` |
| `(manual)` | `( updateHighlights, prefix: ModuleHost.Bind(typeof(VanillaWorldHighlights), nameof(UpdateHighlightsP` | `Prefix` | `Source/Client/Core/VanillaWorldHighlights.cs:20` |
| `(manual)` | `(ac, prefix: ModuleHost.Bind(typeof(ConsoleHints), nameof(AutoCompletePrefix)))` | `Prefix` | `Source/Client/Hints/ConsoleHints.cs:31` |
| `(manual)` | `(AccessTools.Method(character, nameof(Character.Control), new[] { typeof(float), typeof(Camera) }), ` | `Prefix+Postfix` | `Source/Shared/Core/CharacterControlKernel.cs:42` |
| `(manual)` | `(AccessTools.Method(character, nameof(Character.Kill), new[] { typeof(CauseOfDeathType), typeof(Affl` | `Prefix+Postfix` | `Source/Shared/Core/CharacterControlKernel.cs:33` |
| `(manual)` | `(AccessTools.Method(character, nameof(Character.Revive), new[] { typeof(bool), typeof(bool) }), pref` | `Prefix+Postfix` | `Source/Shared/Core/CharacterControlKernel.cs:31` |
| `(manual)` | `(AccessTools.Method(client, "OnClientPeerDisconnect", new[] { typeof(PeerDisconnectPacket) }), prefi` | `Prefix` | `Source/Client/Networking/ClientJoin.cs:407` |
| `(manual)` | `(AccessTools.Method(client, "OnConnectionInitializationComplete", Type.EmptyTypes), postfix: ModuleH` | `Postfix` | `Source/Client/Networking/ClientJoin.cs:405` |
| `(manual)` | `(AccessTools.Method(client, nameof(GameClient.Update), new[] { typeof(float) }), prefix: ModuleHost.` | `Prefix` | `Source/Client/Networking/ClientJoin.cs:403` |
| `(manual)` | `(AccessTools.Method(typeof(PlayerInput), method, new[] { typeof(InputType) }), prefix: new HarmonyMe` | `Prefix` | `Source/Client/Vehicles/BOV/Input/VehicleInputOwnership.cs:15` |
| `(manual)` | `(AccessTools.Method(typeof(Ragdoll), method) ?? throw new MissingMethodException(typeof(Ragdoll).Ful` | `Prefix` | `Source/Shared/Vehicles/BOV/Animation/HumanoidPoseDriver.cs:102` |
| `(manual)` | `(AccessTools.PropertyGetter(typeof(CharacterInfo), nameof(CharacterInfo.DisplayName)), postfix: Modu` | `Postfix` | `Source/Client/People/Names.cs:23` |
| `(manual)` | `(AccessTools.PropertySetter(typeof(Item), nameof(Item.Tags)), postfix: ModuleHost.Bind(typeof(Tagged` | `Postfix` | `Source/Shared/Core/Tagged.cs:30` |
| `(manual)` | `(campaignStart, postfix: ModuleHost.Bind(typeof(VanillaLobbyScreen), nameof(CampaignStartPostfix)))` | `Postfix` | `Source/Client/Core/VanillaLobbyScreen.cs:66` |
| `(manual)` | `(ciGui, postfix: ModuleHost.Bind(typeof(NativeWindowMotion), nameof(CustomInterfacePostfix)))` | `Postfix` | `Source/Client/Ui/NativeWindowMotion.cs:63` |
| `(manual)` | `(compLoad, prefix: new HarmonyMethod(typeof(VostokComponentMigration), nameof(ComponentLoadPrefix)) ` | `Prefix` | `Source/Shared/Core/VostokComponentMigration.cs:93` |
| `(manual)` | `(controllerUpdate, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewControllerUpdatePrefix)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:150` |
| `(manual)` | `(crewInteraction, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewInteractionPrefix)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:147` |
| `(manual)` | `(drawOwn, finalizer: ModuleHost.Bind(typeof(InvUi), nameof(DrawOwnFinalizer)))` | `Finalizer` | `Source/Client/Inv/InvUi.cs:115` |
| `(manual)` | `(drawToolTip, prefix: ModuleHost.Bind(typeof(InvUi), nameof(DrawToolTipPrefix)))` | `Prefix` | `Source/Client/Inv/InvUi.cs:112` |
| `(manual)` | `(filter, transpiler: massPolicy)` | `Transpiler` | `Source/Shared/Vehicles/BOV/Physics/VehicleProjectileContactPolicy.cs:22` |
| `(manual)` | `(gameScreenUpdate, postfix: new HarmonyMethod(typeof(VehicleOptics), nameof(VehicleOptics.UpdateInpu` | `Postfix` | `Source/Shared/Vehicles/BOV/Plugin.cs:182` |
| `(manual)` | `(guiUpdateList, prefix: new HarmonyMethod(typeof(VehicleCrewHud), nameof(VehicleCrewHud.AddToGUIUpda` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:187` |
| `(manual)` | `(impact, transpiler: massPolicy)` | `Transpiler` | `Source/Shared/Vehicles/BOV/Physics/VehicleProjectileContactPolicy.cs:23` |
| `(manual)` | `(impactSound, prefix: new HarmonyMethod(typeof(VehicleContactAudio), nameof(VehicleContactAudio.Ragd` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:212` |
| `(manual)` | `(inventoryKey, prefix: new HarmonyMethod(typeof(VehicleInputOwnership), nameof(InventoryInput)))` | `Prefix` | `Source/Client/Vehicles/BOV/Input/VehicleInputOwnership.cs:18` |
| `(manual)` | `(isKeyDown, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewRagdollPrefix)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:154` |
| `(manual)` | `(isKeyHit, prefix: new HarmonyMethod(typeof(Plugin), nameof(CrewKeyHitPrefix)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:159` |
| `(manual)` | `(itemLoad, prefix: new HarmonyMethod(typeof(VostokComponentMigration), nameof(ItemLoadPrefix)) { pri` | `Prefix` | `Source/Shared/Core/VostokComponentMigration.cs:88` |
| `(manual)` | `(itemRemove, postfix: new HarmonyMethod(typeof(Plugin), nameof(ItemRemovedPostfix)))` | `Postfix` | `Source/Shared/Vehicles/BOV/Plugin.cs:143` |
| `(manual)` | `(method, postfix: new HarmonyMethod(typeof(VehicleHoverFit), nameof(IsMouseOnPostfix)))` | `Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleHoverFit.cs:18` |
| `(manual)` | `(method, transpiler: patch)` | `Transpiler` | `Source/Client/Vehicles/BOV/Presentation/TruckRoadCamera.cs:49` |
| `(manual)` | `(ModuleHost.ResolveItemLoad(), postfix: ModuleHost.Bind(typeof(Tagged), nameof(LoadPostfix)))` | `Postfix` | `Source/Shared/Core/Tagged.cs:28` |
| `(manual)` | `(moveCamera, prefix: new HarmonyMethod(typeof(VehicleOptics), nameof(MoveCameraPrefix)), postfix: ne` | `Prefix+Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleOptics.cs:158` |
| `(manual)` | `(nativeSetter, prefix: new HarmonyMethod(typeof(MapModule), nameof(NativeWrite)) { priority = Priori` | `Prefix` | `Source/Shared/World/MapModule.cs:32` |
| `(manual)` | `(projectileImpact, prefix: new HarmonyMethod(typeof(Plugin), nameof(ProjectileImpactPrefix)), postfi` | `Prefix+Postfix` | `Source/Shared/Vehicles/BOV/Plugin.cs:165` |
| `(manual)` | `(projectileLaunch, postfix: new HarmonyMethod(typeof(Plugin), nameof(ProjectileLaunchPostfix)))` | `Postfix` | `Source/Shared/Vehicles/BOV/Plugin.cs:171` |
| `(manual)` | `(rac, postfix: ModuleHost.Bind(typeof(ConsoleHints), nameof(ResetPostfix)))` | `Postfix` | `Source/Client/Hints/ConsoleHints.cs:33` |
| `(manual)` | `(readMethod, prefix: new HarmonyMethod(typeof(VostokNet), prefixName) { priority = Priority.First })` | `Prefix` | `Source/Shared/Core/VostokNet.cs:1154` |
| `(manual)` | `(shouldDrawInventory, prefix: new HarmonyMethod(typeof(Plugin), nameof(ShouldDrawInventoryPrefix)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:192` |
| `(manual)` | `(standing, transpiler: new HarmonyMethod(typeof(SnowContacts), nameof(AdaptStanding)))` | `Transpiler` | `Source/Shared/Weather/Snow/SnowContacts.Stance.cs:21` |
| `(manual)` | `(step, prefix: new HarmonyMethod(typeof(MapModule), nameof(BeforeStep)) { priority = Priority.First ` | `Prefix` | `Source/Shared/World/MapModule.cs:33` |
| `(manual)` | `(step, prefix: new HarmonyMethod(typeof(Plugin), nameof(WorldStepPrefix)), postfix: new HarmonyMetho` | `Prefix+Postfix` | `Source/Shared/Vehicles/BOV/Plugin.cs:138` |
| `(manual)` | `(target, postfix: method)` | `Postfix` | `Source/Client/Inv/InvUi.cs:774` |
| `(manual)` | `(target, postfix: new HarmonyMethod(typeof(VehicleCabinVoice), nameof(Colour)))` | `Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleCabinVoice.cs:28` |
| `(manual)` | `(target, prefix, postfix, finalizer: finalizer)` | `Finalizer` | `Source/Shared/Core/GunfireAcoustics.cs:313` |
| `(manual)` | `(target, prefix: method)` | `Prefix` | `Source/Client/Inv/InvUi.cs:772` |
| `(manual)` | `(target, prefix: new HarmonyMethod(typeof(ForeignHits), nameof(Intercept)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Damage/ForeignHits.cs:16` |
| `(manual)` | `(target, prefix: new HarmonyMethod(typeof(VehicleCrewScreen), prefix))` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleCrewScreen.cs:37` |
| `(manual)` | `(target, prefix: new HarmonyMethod(typeof(VehiclePlatformMotion), nameof(BeforeStanding)), postfix: ` | `Finalizer` | `Source/Shared/Vehicles/BOV/Physics/VehiclePlatformMotion.cs:36` |
| `(manual)` | `(target, transpiler: new HarmonyMethod(typeof(WeatherScenePipeline), nameof(Inject)))` | `Transpiler` | `Source/Client/Weather/WeatherScenePipeline.cs:23` |
| `(manual)` | `(update, postfix: ModuleHost.Bind(typeof(ProfilePanel), nameof(LobbyTickPostfix)))` | `Postfix` | `Source/Client/People/ProfilePanel.cs:84` |
| `(manual)` | `(update, prefix: ModuleHost.Bind(typeof(AssetLifecycle), nameof(Tick)))` | `Prefix` | `Source/Client/Assets/AssetLifecycle.cs:42` |
| `(manual)` | `(updateNetPosition, prefix: new HarmonyMethod(typeof(Plugin), nameof(VehiclePositionPrefix)))` | `Prefix` | `Source/Shared/Vehicles/BOV/Plugin.cs:209` |
| `(manual)` | `(wrapperSetter, prefix: new HarmonyMethod(typeof(MapModule), nameof(WrapperWrite)) { priority = Prio` | `Prefix` | `Source/Shared/World/MapModule.cs:31` |
| `(unknown)` | `(ctor/unknown)` | `Postfix` | `Source/Client/Weather/MapWallSnow.cs:67` |
| `(unknown)` | `(ctor/unknown)` | `Prefix` | `Source/Client/Weather/MapWallSnow.cs:39` |
| `(unknown)` | `(ctor/unknown)` | `Postfix` | `Source/Client/Inv/InvUi.cs:762` |
| `(unknown)` | `(ctor/unknown)` | `Prefix` | `Source/Client/Inv/InvUi.cs:760` |
| `(unknown)` | `(ctor/unknown)` | `Prefix` | `Source/Shared/Thermal/Game/ThermalTraceCapture.cs:76` |
| `Affliction` | `ShouldShowIcon` | `Postfix` | `Source/Client/Med/MedUi.cs:16` |
| `AnimController` | `HandIK` | `Prefix` | `Source/Client/Rp/EmoteView.cs:63` |
| `AnimController` | `UpdateAnimations` | `Finalizer` | `Source/Client/Rp/EmoteView.cs:59` |
| `AnimController` | `UpdateAnimations` | `Prefix+Postfix` | `Source/Client/Auth/SwipeView.cs:55` |
| `Barotrauma.ContentPackageManager.EnabledPackages` | `SortContent` | `Postfix` | `Source/Client/Assets/AssetLifecycle.cs:40` |
| `Barotrauma.Lights.LightManager` | `UpdateObstructVision` | `Prefix` | `Source/Client/Cinematics/CinematicClient.cs:83` |
| `Barotrauma.Sounds.VoipSound` | `ApplyFilters` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleRadioAudio.cs:67` |
| `Camera` | `MoveCamera` | `Prefix` | `Source/Client/Cinematics/CinematicClient.cs:76` |
| `Camera` | `UpdateTransform` | `Prefix+Postfix` | `Source/Client/Cinematics/CinematicClient.cs:77` |
| `Character` | `CanAccessInventory` | `Prefix` | `Source/Shared/Vehicles/BOV/Physics/VehicleCrewInteraction.cs:10` |
| `Character` | `CanAccessInventory` | `Finalizer` | `Source/Shared/Rp/Game/RpAccess.cs:13` |
| `Character` | `CanInteractWith` | `Postfix` | `Source/Shared/Rp/Game/RpAccess.cs:16` |
| `Character` | `CanSeeTarget` | `Postfix` | `Source/Shared/Vehicles/BOV/Physics/VehicleSmokeSystem.cs:21` |
| `Character` | `Control` | `Prefix+Postfix` | `Source/Shared/Cinematics/Game/CinematicModule.cs:16` |
| `Character` | `Control` | `Postfix` | `Source/Shared/Blink/BlinkModule.cs:19` |
| `Character` | `Control` | `Prefix+Postfix` | `Source/Shared/Stamina/StaminaModule.cs:13` |
| `Character` | `ControlLocalPlayer` | `Postfix` | `Source/Client/Rp/Targeting.cs:28` |
| `Character` | `ControlLocalPlayer` | `Postfix` | `Source/Client/Rp/RpClient.cs:56` |
| `Character` | `ControlLocalPlayer` | `Postfix` | `Source/Client/Rp/ActPanel.cs:38` |
| `Character` | `ControlLocalPlayer` | `Postfix` | `Source/Client/Rec/Visions.cs:47` |
| `Character` | `ControlLocalPlayer` | `Postfix` | `Source/Client/Rec/Memory.cs:64` |
| `Character` | `ControlLocalPlayer` | `Prefix+Postfix` | `Source/Client/Pool/PoolClient.cs:61` |
| `Character` | `ControlLocalPlayer` | `Prefix+Postfix` | `Source/Client/Pc/PcScreen.cs:67` |
| `Character` | `ControlLocalPlayer` | `Prefix+Postfix` | `Source/Client/Paper/PaperClient.cs:20` |
| `Character` | `DoVisibilityCheck` | `Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleThermalMask.cs:37` |
| `Character` | `Draw` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleBoardingOcclusion.cs:33` |
| `Character` | `Draw` | `Prefix` | `Source/Client/Rp/RpClient.cs:51` |
| `Character` | `Draw` | `Postfix` | `Source/Client/Rec/Visions.cs:49` |
| `Character` | `DrawFront` | `Prefix+Postfix` | `Source/Client/Rp/RpClient.cs:53` |
| `Character` | `DrawFront` | `Postfix` | `Source/Client/Auth/SwipeView.cs:58` |
| `Character` | `DrawHUD` | `Postfix` | `Source/Client/Core/HudFrame.cs:16` |
| `Character` | `IsInventoryAccessibleTo` | `Postfix` | `Source/Shared/Rp/Game/RpAccess.cs:11` |
| `Character` | `IsKeyDown` | `Prefix` | `Source/Shared/Cinematics/Game/CinematicModule.cs:13` |
| `Character` | `IsKeyHit` | `Prefix` | `Source/Shared/Cinematics/Game/CinematicModule.cs:14` |
| `Character` | `Kill` | `Postfix` | `Source/Server/Rec/CamHost.cs:885` |
| `Character` | `Remove` | `Postfix` | `Source/Server/Life/LifeHost.cs:27` |
| `Character` | `Remove` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleThermalMask.cs:39` |
| `Character` | `Remove` | `Postfix` | `Source/Shared/Core/Humans.cs:15` |
| `Character` | `SaveInventory` | `Postfix` | `Source/Shared/Core/VanillaHotbarSlots.cs:29` |
| `Character` | `ShowSpeechBubble` | `Prefix` | `Source/Client/Hud/Speech.cs:59` |
| `Character` | `SpawnInventoryItemsRecursive` | `Prefix` | `Source/Shared/Core/VanillaHotbarSlots.cs:32` |
| `CharacterHealth` | `.ctor` | `Postfix` | `Source/Client/Core/CharacterCornerPresentation.cs:22` |
| `CharacterHealth` | `GetSuitableTreatments` | `Finalizer` | `Source/Client/Med/MedUi.cs:18` |
| `CharacterHealth` | `SetHealthBarVisibility` | `Prefix` | `Source/Client/Core/CharacterCornerPresentation.cs:26` |
| `CharacterHealth` | `UpdateStatusHUD` | `Postfix` | `Source/Client/Core/VanillaAfflictionHud.cs:18` |
| `CharacterHUD` | `Draw` | `Finalizer` | `Source/Client/Core/CharacterCornerPresentation.cs:10` |
| `CharacterHUD` | `MouseOnCharacterPortrait` | `Prefix` | `Source/Client/Core/CharacterCornerPresentation.cs:14` |
| `CharacterInventory` | `.ctor` | `Prefix` | `Source/Shared/Core/VanillaHotbarSlots.cs:25` |
| `ChatBox` | `AddMessage` | `Prefix+Postfix` | `Source/Client/Hud/ChatType.cs:68` |
| `ChatBox` | `AddMessage` | `Postfix` | `Source/Client/Rec/Memory.cs:66` |
| `ChatBox` | `AddMessage` | `Prefix` | `Source/Client/People/Names.cs:25` |
| `ChatBox` | `Update` | `Postfix` | `Source/Client/Hud/ChatType.cs:71` |
| `ChatBox` | `Update` | `Postfix` | `Source/Client/Auth/RadioUi.cs:23` |
| `CrewManager` | `CreateReportButtons` | `Prefix` | `Source/Client/Hud/ReportButtons.cs:8` |
| `CrewManager` | `UpdateReports` | `Prefix` | `Source/Client/Hud/ReportButtons.cs:9` |
| `Explosion` | `DamageCharacters` | `Finalizer` | `Source/Shared/Vehicles/BOV/Physics/VehicleCrewProtection.cs:11` |
| `FarseerPhysics.Dynamics.Contacts.Contact` | `Update` | `Prefix+Postfix` | `Source/Shared/Vehicles/BOV/Plugin.cs:120` |
| `GameClient` | `SendJoinOngoingRequest` | `Prefix` | `Source/Client/Assets/AssetLifecycle.cs:48` |
| `GameClient` | `SendStartGameResponse` | `Prefix` | `Source/Client/Assets/AssetLifecycle.cs:50` |
| `GameClient` | `StartGame` | `Prefix` | `Source/Client/Assets/AssetLifecycle.cs:52` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Motion/MotionClient.cs:22` |
| `GameMain` | `Draw` | `Postfix` | `Source/Client/Ui/UiDiagnostics.cs:25` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Ui/StatsPanel.cs:21` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Ui/NativeWindowMotion.cs:52` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Ui/NativeTooltipMotion.cs:61` |
| `GameMain` | `Draw` | `Postfix` | `Source/Client/Rendering/OffscreenPhase.cs:28` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Rendering/OffscreenPhase.cs:26` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Pool/PoolClient.cs:57` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Pc/PcScreen.cs:76` |
| `GameMain` | `Draw` | `Prefix` | `Source/Client/Paper/PaperClient.cs:25` |
| `GameMain` | `Update` | `Postfix` | `Source/Client/Cinematics/CinematicClient.cs:74` |
| `GameScreen` | `AddToGUIUpdateList` | `Postfix` | `Source/Client/Ui/RetroWindows.cs:118` |
| `GameScreen` | `AddToGUIUpdateList` | `Postfix` | `Source/Client/Pool/PoolClient.cs:60` |
| `GameScreen` | `AddToGUIUpdateList` | `Postfix` | `Source/Client/Pc/PcScreen.cs:70` |
| `GameScreen` | `Draw` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleThermalMask.cs:34` |
| `GameScreen` | `Draw` | `Finalizer` | `Source/Client/Cinematics/CinematicClient.cs:80` |
| `GameScreen` | `DrawMap` | `Transpiler` | `Source/Client/Vehicles/BOV/Presentation/VehicleScenePostProcess.cs:17` |
| `GameScreen` | `DrawMap` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleMeshRenderer.cs:688` |
| `GameScreen` | `DrawMap` | `Prefix` | `Source/Client/Vehicles/BOV/Effects/FxRenderer.cs:46` |
| `GameScreen` | `DrawMap` | `Prefix` | `Source/Client/Fire/BarrelFireModule.cs:13` |
| `GameScreen` | `Update` | `Postfix` | `Source/Client/Rp/RpClient.cs:49` |
| `GameScreen` | `Update` | `Postfix` | `Source/Client/Rp/EmoteView.cs:66` |
| `GameScreen` | `Update` | `Postfix` | `Source/Client/Fire/BarrelFireModule.cs:10` |
| `GameScreen` | `Update` | `Postfix` | `Source/Shared/Bath/Game/BathModule.cs:51` |
| `GameScreen` | `Update` | `Postfix` | `Source/Client/Cinematics/CinematicClient.cs:75` |
| `GameScreen` | `Update` | `Postfix` | `Source/Client/Rec/ScreenCameras.cs:33` |
| `GameScreen` | `Update` | `Postfix` | `Source/Client/Pool/PoolClient.cs:59` |
| `GameServer` | `SendChatMessage` | `Postfix` | `Source/Server/Rec/CamHost.cs:897` |
| `GameServer` | `SetClientCharacter` | `Prefix+Postfix` | `Source/Shared/Core/CharacterControlKernel.cs:39` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Pc/PcHost.cs:57` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Med/MedHost.cs:18` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Cinematics/CinematicServer.cs:33` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Auth/SwipeHost.cs:39` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Rp/RpHost.cs:67` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Rec/CamHost.cs:883` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/Pool/PoolHost.cs:45` |
| `GameServer` | `Update` | `Postfix` | `Source/Server/People/PeopleHost.cs:101` |
| `GUI` | `Draw` | `Postfix` | `Source/Client/Diagnostics/PerformanceOverlay.cs:26` |
| `GUI` | `Draw` | `Postfix` | `Source/Client/Ui/StatsPanel.cs:23` |
| `GUI` | `Draw` | `Postfix` | `Source/Client/Ui/NativeWindowMotion.cs:57` |
| `GUI` | `Draw` | `Postfix` | `Source/Client/Ui/NativeTooltipMotion.cs:63` |
| `GUI` | `Draw` | `Postfix` | `Source/Client/Hints/ConsoleHints.cs:35` |
| `GUI` | `Draw` | `Postfix` | `Source/Client/Cinematics/CinematicClient.cs:79` |
| `GUI` | `DrawBackgroundSprite` | `Prefix` | `Source/Client/Core/VanillaLobbyScreen.cs:62` |
| `GUI` | `DrawCursor` | `Prefix` | `Source/Client/Paper/PaperClient.cs:28` |
| `GUI` | `TogglePauseMenu` | `Postfix` | `Source/Client/Life/LifeUi.cs:20` |
| `GUI` | `UpdateMouseCursorState` | `Postfix` | `Source/Client/Pc/PcScreen.cs:74` |
| `GUIComponent` | `DrawAuto` | `Finalizer` | `Source/Client/Ui/NativeWindowMotion.cs:54` |
| `GUIComponent` | `DrawToolTip` | `Prefix` | `Source/Client/Ui/NativeTooltipMotion.cs:58` |
| `GUIComponent` | `DrawToolTip` | `Prefix` | `Source/Client/Ui/NativeTooltipMotion.cs:55` |
| `HUDLayoutSettings` | `CreateAreas` | `Postfix` | `Source/Client/Core/VanillaAfflictionHud.cs:15` |
| `HumanoidAnimController` | `UpdateAnim` | `Prefix+Postfix` | `Source/Shared/Vehicles/BOV/Animation/HumanoidPoseDriver.cs:98` |
| `HumanoidAnimController` | `UpdateStanding` | `Prefix+Postfix` | `Source/Shared/Intro/IntroPerformance.cs:19` |
| `Item` | `.ctor` | `Postfix` | `Source/Shared/Core/Tagged.cs:26` |
| `Item` | `.ctor` | `Postfix` | `Source/Client/Paper/Faces.cs:53` |
| `Item` | `AddTag` | `Postfix` | `Source/Shared/Core/Tagged.cs:32` |
| `Item` | `Draw` | `Finalizer` | `Source/Client/Vehicles/BOV/Presentation/VehicleBoardingOcclusion.cs:40` |
| `Item` | `Draw` | `Postfix` | `Source/Client/Pool/PoolClient.cs:58` |
| `Item` | `Draw` | `Postfix` | `Source/Client/Pc/PcScreen.cs:80` |
| `Item` | `SecondaryUse` | `Prefix` | `Source/Shared/Vehicles/BOV/Physics/VehicleCrewInteraction.cs:15` |
| `Item` | `SetActiveSprite` | `Postfix` | `Source/Client/Pc/PcMonitors.cs:68` |
| `Item` | `SetActiveSprite` | `Postfix` | `Source/Client/Paper/Faces.cs:55` |
| `Item` | `TryInteract` | `Postfix` | `Source/Server/Auth/SwipeHost.cs:37` |
| `Item` | `TryInteract` | `Postfix` | `Source/Client/Auth/SwipeView.cs:53` |
| `Item` | `Use` | `Prefix` | `Source/Shared/Vehicles/BOV/Physics/VehicleCrewInteraction.cs:13` |
| `LightManager` | `DebugDrawVertices` | `Prefix` | `Source/Client/Fire/BarrelFireModule.cs:15` |
| `Limb` | `Draw` | `Finalizer` | `Source/Client/Vehicles/BOV/Presentation/VehicleBoardingOcclusion.cs:36` |
| `MainMenuScreen` | `AddToGUIUpdateList` | `Prefix` | `Source/Client/Menu/MainMenuView.cs:79` |
| `MainMenuScreen` | `Deselect` | `Postfix` | `Source/Client/Menu/MainMenuView.cs:77` |
| `MainMenuScreen` | `DrawBackground` | `Prefix` | `Source/Client/Menu/MainMenuView.cs:81` |
| `MainMenuScreen` | `Select` | `Postfix` | `Source/Client/Menu/MainMenuView.cs:75` |
| `MainMenuScreen` | `SelectTab` | `Prefix` | `Source/Client/Assets/AssetLifecycle.cs:44` |
| `NetConnection` | `QueueSendMessage` | `Transpiler` | `Source/Shared/Core/SnowDatagrams.cs:20` |
| `NetLobbyScreen` | `.ctor` | `Postfix` | `Source/Client/Core/VanillaLobbyScreen.cs:54` |
| `NetLobbyScreen` | `AddPlayer` | `Postfix` | `Source/Client/People/ProfilePanel.cs:97` |
| `NetLobbyScreen` | `Deselect` | `Prefix` | `Source/Client/People/ProfilePanel.cs:90` |
| `NetLobbyScreen` | `Draw` | `Prefix` | `Source/Client/Core/VanillaLobbyScreen.cs:63` |
| `NetLobbyScreen` | `DrawServerBanner` | `Finalizer` | `Source/Client/Core/VanillaLobbyScreen.cs:58` |
| `NetLobbyScreen` | `Select` | `Postfix` | `Source/Client/Core/VanillaLobbyScreen.cs:56` |
| `NetLobbyScreen` | `Select` | `Postfix` | `Source/Client/Assets/AssetLifecycle.cs:46` |
| `NetLobbyScreen` | `Select` | `Postfix` | `Source/Client/People/ProfilePanel.cs:78` |
| `NetLobbyScreen` | `SetPlayerNameAndJobPreference` | `Postfix` | `Source/Client/People/ProfilePanel.cs:99` |
| `NetLobbyScreen` | `UpdatePlayerFrame` | `Postfix` | `Source/Client/People/ProfilePanel.cs:75` |
| `NetPeer` | `SendMessage` | `Prefix` | `Source/Shared/Core/SnowDatagrams.cs:22` |
| `ParticleManager` | `Draw` | `Postfix` | `Source/Client/Vehicles/BOV/Effects/FxRenderer.cs:49` |
| `ParticleManager` | `Draw` | `Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleTacticalVisuals.cs:331` |
| `Ragdoll` | `GetFloorY` | `Postfix` | `Source/Shared/Vehicles/BOV/Physics/VehiclePlatformMotion.cs:30` |
| `Ragdoll` | `PlayImpactSound` | `Prefix` | `Source/Client/Footsteps/FootstepsModule.cs:8` |
| `Ragdoll` | `RefreshFloorY` | `Prefix` | `Source/Shared/Vehicles/BOV/Physics/VehiclePlatformMotion.cs:28` |
| `Ragdoll` | `UpdateCollisionCategories` | `Postfix` | `Source/Shared/Vehicles/BOV/Physics/VehiclePostureCollision.cs:20` |
| `Ragdoll` | `UpdateNetPlayerPosition` | `Prefix` | `Source/Shared/Vehicles/BOV/Animation/HumanoidPoseDriver.cs:104` |
| `RangedWeapon` | `Use` | `Postfix` | `Source/Server/Rec/CamHost.cs:887` |
| `SoundManager` | `Update` | `Postfix` | `Source/Client/Core/VanillaAudioDevices.cs:25` |
| `SoundPlayer` | `PlaySound` | `Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleCabinAcoustics.cs:21` |
| `SoundPlayer` | `ShouldMuffleSound` | `Postfix` | `Source/Client/Vehicles/BOV/Presentation/VehicleCabinAcoustics.cs:19` |
| `SoundPlayer` | `Update` | `Postfix` | `Source/Client/Meteo/MeteoAmbient.cs:25` |
| `SoundPlayer` | `Update` | `Postfix` | `Source/Client/Ambient/AmbientModule.cs:25` |
| `SoundPlayer` | `UpdateRandomAmbience` | `Prefix` | `Source/Client/Ambient/AmbientModule.cs:22` |
| `SpeechBubbleManager` | `DrawSpeechBubbles` | `Postfix` | `Source/Client/Hud/Speech.cs:61` |
| `SpriteBatch` | `Draw` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleBoardingOcclusion.cs:48` |
| `SpriteBatch` | `Draw` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleBoardingOcclusion.cs:44` |
| `Structure` | `Draw` | `Prefix+Postfix` | `Source/Client/Weather/MapWallSnow.cs:30` |
| `SubEditorScreen` | `AddToGUIUpdateList` | `Postfix` | `Source/Client/Cinematics/CinematicEditor.cs:42` |
| `SubEditorScreen` | `DeselectEditorSpecific` | `Postfix` | `Source/Client/Cinematics/CinematicEditor.cs:43` |
| `SubEditorScreen` | `Draw` | `Prefix` | `Source/Client/Cinematics/CinematicEditor.cs:40` |
| `SubEditorScreen` | `DrawGrid` | `Postfix` | `Source/Client/Cinematics/CinematicEditor.cs:41` |
| `SubEditorScreen` | `Update` | `Postfix` | `Source/Client/Cinematics/CinematicEditor.cs:39` |
| `Submarine` | `DrawFront` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleMeshRenderer.cs:696` |
| `Submarine` | `DrawFront` | `Postfix` | `Source/Client/Fire/BarrelFireModule.cs:14` |
| `Submarine` | `DrawFront` | `Postfix` | `Source/Shared/Bath/Game/BathModule.cs:53` |
| `Submarine` | `DrawPaintedColors` | `Prefix` | `Source/Client/Vehicles/BOV/Presentation/VehicleMeshRenderer.cs:693` |
| `TabMenu` | `.ctor` | `Postfix` | `Source/Client/Ui/NativeWindowMotion.cs:60` |
| `TabMenu` | `CreateInfoFrame` | `Postfix` | `Source/Client/People/Names.cs:29` |
| `TabMenu` | `SelectInfoFrameTab` | `Prefix` | `Source/Client/People/Names.cs:27` |
| `VoipClient` | `Read` | `Postfix` | `Source/Client/Rec/Memory.cs:68` |
| `VoipServer` | `CanReceive` | `Postfix` | `Source/Server/Rec/CamHost.cs:891` |
| `VoipServer` | `Read` | `Postfix` | `Source/Server/Rec/CamHost.cs:889` |
| `VoipServer` | `SendToClients` | `Finalizer` | `Source/Server/Rec/CamHost.cs:893` |
| `WifiComponent` | `CanReceive` | `Postfix` | `Source/Shared/Auth/Game/AuthModule.cs:9` |
| `World` | `Step` | `Prefix` | `Source/Shared/Cinematics/Game/CinematicModule.cs:11` |
