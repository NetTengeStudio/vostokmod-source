# Windows build and isolated deployment

**SOURCE-ONLY: Windows/*.dll в репозитории устарели (от a457e8a) — требуется сборка на Windows-ПК через Verify-Vostok.ps1.** В исходной ветке обе DLL и оба PDB унаследованы из `a457e8a5b26fe987b30ea74052f7219ccef0cb9e`; совпадающие GUID старой пары не доказывают, что собраны новые исходники. Архив исходников заведомо не является готовым модом.

### Только проверка API (Windows или Linux, .NET SDK 8, NuGet)

Из корня исходников, в PowerShell 7:

```powershell
foreach ($side in 'Client','Server') {
    dotnet build tests/Vostok.CompileCheck/Vostok.CompileCheck.csproj -c Release -warnaserror -m:1 -p:UseSharedCompilation=false -p:GameVersion=1.15.40.0 "-p:BuildTarget=$side"
    if ($LASTEXITCODE) { throw "$side compile failed: $LASTEXITCODE" }
}
```

[Vanilla](https://www.nuget.org/packages/Barotrauma.ReferenceAssemblies.Vanilla/1.15.40) и [Libraries](https://www.nuget.org/packages/Barotrauma.ReferenceAssemblies.Libraries/1.15.40) закреплены на точную версию (NuGet нормализует конечный ноль). Не копируйте `tests/**/bin` в игру даже при 0 предупреждений и 0 ошибок.

### Обе релизные пары, затем проверка установки

Нужны PowerShell 7.2+, .NET 8 SDK и **настоящая установка Windows-версии 1.15.40.0** с `Barotrauma.exe`, `DedicatedServer.exe`, обеими игровыми DLL и `Mono.Cecil.dll`. Закройте процессы изолированной копии игры. Работайте в чистом checkout доставленного коммита. Ниже путь к Steam-копии используется **только для чтения**. Вместо наложения на старый каталог готовится новая полная папка. Если под таким именем уже установлен мод, команда остановится; не включайте одновременно его старую копию или Workshop-версию.

```powershell
$ErrorActionPreference = 'Stop'
$env:GamePath = 'C:\Steam\steamapps\common\Barotrauma'
$isolated = 'D:\_AgentArtifacts\runs\baro_isolated'
if (-not (Test-Path "$isolated\LocalMods" -PathType Container)) { throw 'Prepare a separate test installation first.' }
$run = "D:\_AgentArtifacts\runs\vostok-$([guid]::NewGuid().ToString('N'))"
pwsh -NoProfile -File tools/Build-Vostok.ps1 -RunDirectory "$run\build"
if ($LASTEXITCODE) { throw 'Build stopped. Do not copy any old DLL.' }
# Build calls Verify-Vostok.ps1 -Check Both against GamePath, then -Check Package against the new overlay.
# No shader sources changed? The publisher validates recorded binaries; use -Shaders with mgfxc for fresh shader compilation.
$bundle = "$run\build\bundle"
$stage = "$run\VostokMod"
New-Item -ItemType Directory -Path $stage | Out-Null
Copy-Item -LiteralPath 'Content','Shaders','filelist.xml','PluginInfo.xml' -Destination $stage -Recurse
Copy-Item -Path "$bundle\*" -Destination $stage -Recurse -Force
pwsh -NoProfile -File tools/Verify-Vostok.ps1 -Check Xml -ModRoot $stage
if ($LASTEXITCODE) { throw 'Incomplete mod content.' }
pwsh -NoProfile -File tools/Verify-Vostok.ps1 -Check Package -ManifestRoot $stage
if ($LASTEXITCODE) { throw 'Windows DLL/PDB do not match these exact sources. Do not deploy.' }
$dest = Join-Path "$isolated\LocalMods" 'VostokMod'
if (Test-Path $dest) { throw "Destination already exists: $dest" }
[IO.Directory]::Move($stage, $dest)    # same disk; never overwrites an existing mod
```

Если нужно только собрать DLL/PDB без создания пакета: `pwsh -NoProfile -File tools/Verify-Vostok.ps1 -Check Both -OutputDirectory D:/_AgentArtifacts/runs/verify`. Для установки используйте полный процесс выше. `-Check Xml` проверяет структуру, **не** свежесть. `-Check Package` проверяет идентичность DLL, версию ссылки на движок, CodeView GUID/Stamp/Age и контрольные суммы полного набора исходников из portable PDB (включая файл доступа production-сборки). Несовпадение байтов, в том числе после изменения окончаний строк в исходниках, требует повторной сборки в этом checkout. Проверка не подтверждает запуск игры, соединение клиента и сервера или подлинность издателя.

### Overlay semantics

A successful build publishes exactly one new `bundle` directory beneath its run path. It is an **overlay** (the client/server DLLs and portable PDBs, the manifest pair and both profiles of every listed shader); it is not a self-contained mod or an installed/game-verified package. `bundle.json` lists individual artifact hashes and distinguishes recorded shaders from compilation and optional verification from live gameplay. `sourceHead` identifies the checkout base, not uncommitted changes. A failure before publication removes its pending overlay and retains the run/log directory, without modifying an older bundle. Destinations are immutable by this publisher; it does not support replacing in-use installations.

Without `-Shaders`, fallback is limited to the exact recorded shader source, extra input and artifact bytes in `ShaderInventory.json` (text input hashes normalize CRLF). An added/removed source, include, profile, or unrecognized output does not silently fall back. After an intentional shader set change, review the inventory update and run shader compilation, verifier, and native DX/GL gates separately. An MGFX header/byte match alone is not native shader-load evidence.

`Fast-Vostok -Deploy` now produces an isolated overlay and never writes to the game. It requires both targets (except `-ShadersOnly`) and both profiles; it skips the SnowVerify harness. Without `-Deploy`, incremental/partial shaders go only to `CacheRoot/shader_preview`. Shader reload and LocalMods deployment are not part of this publisher.

Run `pwsh -NoProfile -File tools/Build/Test-ReleaseBundle.ps1` for offline positive and negative checks of the recorded pairs, portable CodeView fields, inventory, and publication primitive. This uses the tracked artifact bytes and does not compile or deploy.

Run `pwsh -NoProfile -File tools/Build/Test-ManagedSource.ps1` with .NET 8 SDK. This builds a small portable-PDB fixture offline, accepts the matching source tree, and then rejects an addition, edit and removal. Only a real Windows build and playtest can attest to the game.

To run the SnowVerify harness outside the publisher, select the newly verified package explicitly. It no longer accepts `Windows/Client` from the source checkout by default. From the same PowerShell session that set `GamePath` and `$bundle` above:

```powershell
$env:VOSTOK_STAGED_CLIENT_DLL = Join-Path $bundle 'Windows/Client/VostokModClient.dll'
dotnet run --project tools/SnowVerify/VostokSnowVerify.csproj -c Release
```

The build checks both DLL/PDB pairs against the source before staging the client beside the harness. A later capture compares the game DLL with that staged build, not with the historical Git copy.
