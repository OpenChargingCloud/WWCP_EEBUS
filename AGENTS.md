# Working on WWCP_EEBUS

This repository is the EEBUS stack: SHIP, SPINE and the use cases. Its
conformance and interoperability tests, the work plan and the architecture
decisions are in
[EEBUSConformanceTests](https://github.com/OpenChargingCloud/EEBUSConformanceTests),
which has this repository as its submodule `libs/WWCP_EEBUS`. If you work
there, its `AGENTS.md` applies as well. Use English for code, comments,
documentation and commit messages.

## Find the right place

| Area | Where |
| --- | --- |
| SHIP messages and the JSON of the wire | `WWCP_EEBUS_SHIP/Messages/`, `WWCP_EEBUS_SHIP/DataStructures/EEBUSJSON.cs` |
| Handshake, timers, sockets, pairing | `WWCP_EEBUS_SHIP/Connection/`, `WWCP_EEBUS_SHIP/Node/` |
| Certificates, SKI, TLS, and mDNS | `WWCP_EEBUS_SHIP/Certificates/`, `WWCP_EEBUS_SHIP/Discovery/` |
| SPINE data model, **generated** | `WWCP_EEBUS_SPINE/Model/` |
| Behaviour of generated types, hand-written types | `WWCP_EEBUS_SPINE/Additions/`, `WWCP_EEBUS_SPINE/DataStructures/` |
| Partial reads and writes | `WWCP_EEBUS_SPINE/Update/` |
| Devices, features, node management, heartbeat | `WWCP_EEBUS_SPINE/Core/` |
| SPINE over a SHIP connection | `WWCP_EEBUS_SPINE/Core/SPINEOverSHIP.cs` |
| What all use cases have in common | `WWCP_EEBUS_UseCases/AUseCase.cs`, `UseCaseFeature.cs`, `UseCaseIds.cs` |
| Code shared by similar use cases | `WWCP_EEBUS_UseCases/LimitationOfPower/` (LPC, LPP), `Monitoring/`, `ChargingCurrent/` |
| Bridge to WWCP, not tested and not usable yet | `WWCP_EEBUS_Adapter/`, see its own README |

SHIP, SPINE and the use cases build on Styx and Hermod only. Do not let them
depend on WWCP_Core or on the adapter.

## Rules to keep

- **Do not edit `WWCP_EEBUS_SPINE/Model/`.** `Apps/EEBUSModelGen` in
  EEBUSConformanceTests writes it from the official XSDs. Change the generator,
  or add to the partial classes below `Additions/`.
- **Never read the clock statically.** Everything which depends on time takes a
  `TimeProvider`: no `DateTime.UtcNow` and no `Timestamp.Now` of Styx. Tests
  advance a `FakeTimeProvider` instead of sleeping. (The adapter is older than
  this rule.)
- **Keep the order of JSON elements.** EEBUS writes an object as an ordered
  array, so never put a dictionary on the way to the wire.
- **Each feature type occurs at most once per entity**, whatever its role. Use
  cases act through the one client feature `AUseCase.ClientFeature()` returns.
- **Several use cases share one feature.** Never take the first entry of a list
  or write a list as if it were yours alone. Remember the identifiers of your
  own entries, and get new ones from `UseCaseIds.NextFree`.
- **Do not wait for a partner while handling a datagram.** Its answer is
  processed after the datagram you are handling, so both would wait until the
  timeout. The loopback of the tests hides this, a real connection does not.
- **Similar use cases share their code through a profile** which names the
  differences. Do not copy a use case to change a few words.
- **Limits are magnitudes in the API.** Only the production limit is negative
  on the wire, and `PowerLimitationProfile.ToWire` and `FromWire` are the one
  place which knows it.
- **Quote the rule you implement**, e.g. `[LPC-919]`, but only if you have seen
  it. The EEBUS documents are licensed material: never commit them, and say so
  if you could not check something against them.

## Build and test

You need the .NET 11 SDK. The solution expects its dependencies as sibling
directories: Styx, Hermod, WWCP_Core, WWCP_POI, MetrologicalCBOR.NET, COSE.NET
and TOTP.NET. A checkout of EEBUSConformanceTests with its submodules has
exactly this layout. If you put the siblings together yourself, set
`MetrologicalCBORProject` as `.github/workflows/ci.yml` does, or COSE.NET may
bring a second copy of that library.

```sh
dotnet build WWCP_EEBUS.sln --configuration Release
dotnet test  WWCP_EEBUS.sln --no-build --configuration Release --filter "TestCategory!=LocalNetwork"
```

- `Loopback` tests use real sockets on this machine and run in the CI.
  `LocalNetwork` needs multicast; only the nightly run tries it.
- Some SPINE tests need the EEBUS documents or `libs/spine-go` of
  EEBUSConformanceTests and are skipped without them. Look at the number of
  tests and not only at the colour.
- The CI builds against the `master` of all siblings. It can turn red without
  a change in this repository; look there first.

## Style

Follow the code around you: framework type names (`String`, `UInt32`,
`Boolean`), aligned columns, `#region` blocks, parameters of public members in
PascalCase, XML documentation which explains the why. New files start with the
Apache 2.0 header of the existing ones. Keep the line endings and the byte order
mark of a file you edit.

## Prepare the change

- Add a test that fails without the change, and see it fail. Where the wire is
  concerned, check the value on the wire: two sides of this stack which share a
  mistake understand each other.
- Then run the conformance suite of EEBUSConformanceTests against the change,
  and its interoperability tests (Linux or WSL, with Go) if the wire changed.
- Record defects and contradictions in its `docs/spec-deviations.md`.
- Commit and push here first; EEBUSConformanceTests moves its pin afterwards.
- Stage files by name. Do not commit or push without being asked to.
- State which checks you ran, with the numbers, and which you left out.
