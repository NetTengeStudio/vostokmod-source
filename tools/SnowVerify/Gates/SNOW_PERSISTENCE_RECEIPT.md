# Snow persistence: external diagnostic build receipt

For the isolated Windows fixture, supply both `-BuildRoot` and `-BuildReceipt`;
choose a **new** `-OutDir` not inside the checkout. The checkout must be clean and
the isolated stand and `GamePath` must both contain Barotrauma **1.15.40.0**.

At build time, record the full `git rev-parse --verify HEAD` from the exact clean
checkout used to build the Client with `VOSTOK_DIAG` enabled and the matching
Server. From that output, compute each DLL's SHA-256 with
`Get-FileHash -Algorithm SHA256 -LiteralPath <dll>`. Save the following JSON with
the external build output; do not make a receipt retroactively for unknown DLLs:

```json
{
  "schema": "vostok.external-diagnostic-build/1",
  "sourceHead": "<40 lowercase hexadecimal digits>",
  "sourceClean": true,
  "gameVersion": "1.15.40.0",
  "vostokDiag": true,
  "clientSha256": "<64 hexadecimal digits>",
  "serverSha256": "<64 hexadecimal digits>"
}
```

```powershell
pwsh -File tools/SnowVerify/Gates/SnowPersistence.ps1 -GameDir D:/_AgentArtifacts/runs/baro_isolated -BuildRoot D:/path/to/diag-build -BuildReceipt D:/path/to/diag-build/receipt.json -OutDir D:/_AgentArtifacts/runs/new-footprint-run
```

The operator receipt and the selected DLL hashes are checked, and the client
probe independently reports the loaded runtime MVID and game version. The
receipt is not signed build attestation. Provenance remains **NOT VERIFIED**
and `candidateLiveVerified` is never true from this tool. Exit 0 means only that
the instrumented tests passed on those exact bytes, not that this Git candidate
has passed a live game gate or ordinary-input acceptance.
