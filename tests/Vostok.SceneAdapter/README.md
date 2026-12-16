# Weather DrawMap adapter contract

Run with the .NET 8 SDK:

```sh
dotnet run --project tests/Vostok.SceneAdapter/Vostok.SceneAdapter.csproj -c Release
```

This console test links the production `WeatherScenePipeline.cs` and runs it
through HarmonyX, so the load of the SpriteBatch and the original branch
target are exercised by the JIT. The stand-in GameScreen deliberately models
the native call sequence, not the native graphics implementation. Cases
cover all combinations of lighting and LOS, reverting the patch, and failing
closed when the expected IL is absent, ambiguous, or crosses an exception
boundary.

The native client DrawMap implementation at FakeFishGames/Barotrauma refs
`f3a7e789eda4d6ad3e338e68af66b3814732591a` (1.15.33.2) and
`de22774ea772087b3d97247454d5c374cb83a01f` (1.15.38.1) was byte-identical
for the reviewed source file. Native runtime IL, actual texture contents,
and the behavior of the complete game mod still need the in-game gate
described in the repository's AGENTS.md.
