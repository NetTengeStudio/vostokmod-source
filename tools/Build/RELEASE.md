# Isolated build outputs, not deployment

With PowerShell 7.2+, .NET 8, and `GamePath` pointing to an authorized Barotrauma 1.15.40.0 API installation:

```powershell
pwsh -NoProfile -File tools/Build-Vostok.ps1 -Shaders -OutputRoot YOUR_ISOLATED_ARTIFACTS
pwsh -NoProfile -File tools/Verify-Vostok.ps1 -Check Both -RunDirectory NEW_BUILD_DIRECTORY
```

A successful build publishes exactly one new `bundle` directory beneath its run path. It is an **overlay** (the client/server DLLs and portable PDBs, the manifest pair and both profiles of every listed shader); it is not a self-contained mod or an installed/game-verified package. `bundle.json` lists individual artifact hashes and distinguishes recorded shaders from compilation and optional verification from live gameplay. `sourceHead` identifies the checkout base, not uncommitted changes. A failure before publication removes its pending overlay and retains the run/log directory, without modifying an older bundle. Destinations are immutable by this publisher; it does not support replacing in-use installations.

Without `-Shaders`, fallback is limited to the exact recorded shader source, extra input and artifact bytes in `ShaderInventory.json` (text input hashes normalize CRLF). An added/removed source, include, profile, or unrecognized output does not silently fall back. After an intentional shader set change, review the inventory update and run shader compilation, verifier, and native DX/GL gates separately. An MGFX header/byte match alone is not native shader-load evidence.

`Fast-Vostok -Deploy` now produces an isolated overlay and never writes to the game. It requires both targets (except `-ShadersOnly`) and both profiles; it skips the SnowVerify harness. Without `-Deploy`, incremental/partial shaders go only to `CacheRoot/shader_preview`. Shader reload and LocalMods deployment are not part of this publisher.

Run `pwsh -NoProfile -File tools/Build/Test-ReleaseBundle.ps1` for offline positive and negative checks of the recorded pairs, portable CodeView fields, inventory, and publication primitive. This uses the tracked artifact bytes and does not compile or deploy.
