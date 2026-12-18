# Vostok.SnowScene

Run from the mod root on a DX11 host with the current client build, matching snow and skylight MGFX files, and the game content available to the test process.

```powershell
$env:GamePath = 'C:/Steam/steamapps/common/Barotrauma'
dotnet run --project tests/Vostok.SnowScene -c Release -- D:/_AgentArtifacts/runs/snow-scene
```

Set `-p:VostokClientDll=...` before `--` to point at a clean build. The runner imports the existing renderer dependencies and compiles its own entry point. It does not run the old SnowVerify entry point. The process returns the number of failed checks. Check the printed DLL MVID, layout hash and all failure messages.

* The 44-shape subset in `captures/final_audit/geometry.json` is rebuilt with the active topology. The archived full-layout hash differs. X, stance/sole offsets and motion come from the walk capture, re-anchored on the current snow surface. The pressure calculation uses the stock XML, native Farseer shapes and the production contact weighting, seating and stamp path. It does not run character IK or Harmony. A stop follows the captured steps. The first 84 ticks contain movement and standing, followed by recovery up to tick 240. The exact 83-operation expectation is tied to this recording and configuration.
* Client and authoritative fields run in process. Control headers carry sequence IDs. The server independently computes contacts. Journal pages use SnowLink framing, fragmentation, receipt, acknowledgement, split replay and adoption. No live sockets, real packet delay or live dispatcher are involved.
* The truck starts at the recorded K-4310 position. The moving three-axle load, sixteen skid sections and the two repeated deposits are controlled inputs. The server field is compared with the remote compact preview across 120 ticks. Check each axle, pitch and alternating mode, plus the 180-tick heap rest and mass residual.
* `slabs.json` contains CC_CW_H4 polygon coordinates in local metres from the archived session `20261208-212425-8298847-18936/geometry.json`. The open porch includes hull 1429. The closed control adds a pillar. The V is tested both at equilibrium and after scouring. Images suffixed `fixtures` show actual fixture boundaries in grey with no game art. Transparent images retain coverage for inspection.
* DX11 uses the production mesh, atlas and compiled shader. The lamp and dusk inputs are controlled. The two sky images isolate SceneAlpha and BackdropUnderlay with fixed illumination and an empty damage buffer. Black marks occluded sky. A full live capture is required to localize any remaining rectangle. In an SNOW_RD full GPU probe, compare 02m, 02, 06, 06a through 06d, 07, 07a, 07b, 07c, 08 and 11 at the same pixel.
