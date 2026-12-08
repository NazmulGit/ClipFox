# C#-produced folder-relay fixture (TEST ONLY, synthetic)

`chosen/ClipFox Account Sync/` is a folder-relay tree written by the Windows (C#) client. The Swift test
`AccountSyncCSharpFolderFixtureTests` reads it with `AccountSyncFolderRelay` and checks the account file, the signed
roster chain, the recovery record and the item envelope (header and signature). Nothing here is a real account or key:
the account, device and clip were created by a test-only process for this fixture.

## How it was made (CF-SM1 part 2, 2026-12-08)

- Source: commit `619be8c` (branch `feat/dec07-x1-protocol`), exported with `git archive 619be8c windows` into a scratch
  folder; no other worktree was written.
- Built `windows/tests/ClipFox.SyncPeer` (TEST-ONLY device process) with .NET SDK 10.0.404, Release.
- Commands (private state and keys stayed in the scratch folder and are NOT part of this fixture):

```
ClipFox.SyncPeer --private <scratch>/privA --shared <scratch>/shared --now 1796644800000 --name CF-SYNTH-MAC-FIXTURE-A create manual
ClipFox.SyncPeer --private <scratch>/privA --shared <scratch>/shared --now 1796644860000 send "synthetic folder-relay fixture clip for the Swift reader"
```

- Result: account `fr-7b58b4be323b6e2a9d9f1db204686986`, device `72F36BA8-5443-4799-B551-9841828E7AAE`, roster head 1,
  epoch 1, one item.

## What it proves and what it does not

- Proves: Swift reads the C# folder layout (file names, containers, account file), verifies the C#-signed roster genesis
  and recovery wrap, and verifies the C# item signature against the roster key. A one-byte change breaks the signature.
- Does not prove decryption: the recovery key and the device's private key are not in the fixture (the test process does
  not export them), so the clip text cannot be opened here. Byte-exact encryption interop is covered by the shared
  CF-X1 vectors in `docs/sync-vectors/`.

## SHA-256

```
e5841fd1871761762f87c5978b8f3169a478a4a9ab4776a799a074e42832044f  account.cfa
5f36965f2b0e54b1fe0e8db57d1115b8ad06ba606691062e71714162b37cdbbd  roster/0000000001-f139e2b5fc572b68f49f82061cd74a0a828d17647f9212ecbaf67872853d6fd7.cfre
4cb0ac1b46e39fbfa307e2586ebde821f58e05c5c644a5dc6e0f57a98aa20f4f  devices/72F36BA8-5443-4799-B551-9841828E7AAE/head.cfhd
2ae38aa6b5a226da624ffe6ba828e66d211eb677aaf049f949adc6ba4ea74846  devices/72F36BA8-5443-4799-B551-9841828E7AAE/recovery.cfrr
c380f8764e37244cf72446e08e8d798294f4c259fefc348d730411d04a2fe470  devices/72F36BA8-5443-4799-B551-9841828E7AAE/items/0000000001-d9c1047c1e3c46e59a5fc7dc85e42c09-01799236860.cfit
```
