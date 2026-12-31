# WWCP EEBUS

[![CI](https://github.com/OpenChargingCloud/WWCP_EEBUS/actions/workflows/ci.yml/badge.svg)](https://github.com/OpenChargingCloud/WWCP_EEBUS/actions/workflows/ci.yml)
[![Nightly](https://github.com/OpenChargingCloud/WWCP_EEBUS/actions/workflows/nightly.yml/badge.svg)](https://github.com/OpenChargingCloud/WWCP_EEBUS/actions/workflows/nightly.yml)

This software libraries will allow the communication between World Wide Charging Protocol (WWCP)
entities and entities implementing the _EEBUS Protocol(s)_, which are defined by the
[_EEBUS Initiative e.V._](https://www.eebus.org). EEBUS enables energy management relevant devices
in buildings to connect and interact with each other and with grid and market operators.

For more details on the *EEBUS* protocol family please visit https://www.eebus.org.


## Smart Home IP (SHIP)

SHIP is the communication protocol/infrastructure within the *EEBUS* protcol family.
It is based on Multicast DNS Service Discovery and HTTPS WebSockets between devices in home area
networks, but also towards the grid or cloud services. SHIP also defines how to make use of X.509
certificates for mutual authentication and encryption of communication channels.

In contrast to the WWCP, SHIP does ***NOT*** define an *overlay network*. There is also no routing
or forwarding of messages defined.


## Smart Premises Interoperable Neutral-Message Exchange (SPINE)

SPINE is the higher level protocol of the *EEBUS* family and runs on top of SHIP.
It defines data structures and message exchanges between devices.


## Repository layout

| Project | Content |
|---------|---------|
| `WWCP_EEBUS_SHIP` | SHIP 1.0.1: messages, EEBUS-JSON, message exchange state machines, mDNS discovery, certificates/SKI |
| `WWCP_EEBUS_SPINE` | SPINE 1.3.0: data model, device/entity/feature model, node management |
| `WWCP_EEBUS_UseCases` | EEBUS use cases (LPC, LPP, MPC, MGCP, OPEV, OSCEV, ...) |
| `*_Tests` | NUnit test suites |
| `WWCP_EEBUS_Adapter` | The WWCP/OverlayNetworking integration layer of the original prototype. Part of the solution and built by every CI run, but **not tested** and not usable yet, see its own README |

`SPINEOverSHIP` connects the two halves: it gives a SPINE device the connections of a `SHIPNode`,
discovers every partner which connects, and forgets it when its connection ends.

A lost connection is only opened again if the endpoint is told to keep it:

```csharp
endpoint.Reconnector.KeepConnectedTo(partnerSKI, "192.168.1.5", IPPort.Parse(4712));
endpoint.Reconnector.KeepConnectedTo(partnerSKI);   // wherever its mDNS announcement says it is
```

The second one needs an `ISHIPDiscovery`, which is given to the endpoint and has to be searching.
The partner has to be trusted, and disconnecting from it on purpose ends this.

The SHIP/SPINE/UseCases stack is standalone: it does not know the adapter, and only builds on
[Styx](https://github.com/Vanaheimr/Styx) and [Hermod](https://github.com/Vanaheimr/Hermod),
which are expected as sibling checkouts, as are
[MetrologicalCBOR.NET](https://github.com/Vanaheimr/MetrologicalCBOR.NET), which Styx references,
and [TOTP.NET](https://github.com/Vanaheimr/TOTP.NET), which Hermod references.
`WWCP_EEBUS_Adapter` additionally needs WWCP_Core, WWCP_POI and
[COSE.NET](https://github.com/Vanaheimr/COSE.NET) beside it, and so does building the whole solution.
Keeping the two apart keeps the protocol implementation independently testable. The bridge into WWCP
itself is still missing: how it carries a binary protocol is an open decision, WP-W2 in the
[WORKPLAN](https://github.com/OpenChargingCloud/EEBUSConformanceTests/blob/master/WORKPLAN.md) of
EEBUSConformanceTests.

Conformance and interoperability test suites for this stack (including simulations for the
common e-mobility use cases and interop runs against ship-go/spine-go/eebus-go) live in
[EEBUSConformanceTests](https://github.com/OpenChargingCloud/EEBUSConformanceTests).

All timing relevant components (SHIP handshake timers, heartbeats, failsafe durations, ...)
are driven by a `System.TimeProvider`, never by the wall clock, so that protocol timing can be
tested deterministically.



### Your participation

This software is Open Source under the **Apache 2.0 license** and in some parts **Affero GPL 3.0 license**. We appreciate your participation in this ongoing project, and your help to improve it and the e-mobility ICT in general. If you find bugs, want to request a feature or send us a pull request, feel free to use the normal GitHub features to do so. For this please read the Contributor License Agreement carefully and send us a signed copy or use a similar free and open license.
