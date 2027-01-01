/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of WWCP EEBUS <https://github.com/OpenChargingCloud/WWCP_EEBUS>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using NUnit.Framework;

using Microsoft.Extensions.Time.Testing;

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SHIP.tests
{

    /// <summary>
    /// Tests for the SHIP node: connection registry, double connections and pairing.
    /// </summary>
    [TestFixture]
    public class SHIPNodeTests
    {

        #region Data

        private static readonly SKI  lowSKI   = SKI.Parse("1111111111111111111111111111111111111111");
        private static readonly SKI  highSKI  = SKI.Parse("9999999999999999999999999999999999999999");

        private FakeTimeProvider  timeProvider = null!;
        private SHIPWire          wire         = null!;

        #endregion

        #region SetUp

        [SetUp]
        public void SetUp()
        {
            timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero));
            wire         = new SHIPWire();
        }

        private SHIPNode Node(SKI SKI, Boolean AutoAccept = false, ISHIPTrustStore? TrustStore = null)

            => new (SKI,
                    SHIP_Id.Parse($"node-{SKI.ToString()[..4]}"),
                    TrustStore,
                    AutoAccept,
                    TimeProvider: timeProvider);

        private static Task<SHIPConnection?> Open(SHIPNode Node, SHIPRoles Role, SKI RemoteSKI, ISHIPTransport Transport)

            => Role == SHIPRoles.Client
                   ? Node.ConnectAsync(RemoteSKI, Transport)
                   : Node.AcceptAsync (RemoteSKI, Transport);

        #endregion


        #region TwoNodes_TrustingEachOther_CompleteTheHandshake()

        /// <summary>
        /// Two SHIP nodes which already trust each other complete the handshake
        /// and can exchange SPINE data.
        /// </summary>
        [Test]
        public async Task TwoNodes_TrustingEachOther_CompleteTheHandshake()
        {

            var nodeA       = Node(lowSKI,  TrustStore: new InMemoryTrustStore([ highSKI ]));
            var nodeB       = Node(highSKI, TrustStore: new InMemoryTrustStore([ lowSKI  ]));

            var transportA  = new RecordingTransport(wire);
            var transportB  = new RecordingTransport(wire);

            // The accepting node waits silently, so its connection exists before
            // the connecting node sends its first frame.
            var connectionB = await nodeB.AcceptAsync(lowSKI, transportB);
            transportA.Peer = connectionB;

            var connectionA = await nodeA.ConnectAsync(highSKI, transportA);
            transportB.Peer = connectionA;

            await wire.DeliverAsync();

            Assert.Multiple(() => {
                Assert.That(connectionA!.State,  Is.EqualTo(SHIPMessageExchangeStates.SmeStateComplete), connectionA.Error);
                Assert.That(connectionB!.State,  Is.EqualTo(SHIPMessageExchangeStates.SmeStateComplete), connectionB.Error);
                Assert.That(connectionA!.RemoteSHIPId,  Is.EqualTo(nodeB.SHIPId));
                Assert.That(connectionB!.RemoteSHIPId,  Is.EqualTo(nodeA.SHIPId));
            });

            JObject? received = null;
            nodeB.OnSPINEDataReceived += (node, ski, datagram) => received = datagram;

            await nodeA.SendSPINEDataAsync(highSKI, JObject.Parse(EEBUSJSONTests.StandardJSON));
            await wire.DeliverAsync();

            Assert.That(received, Is.Not.Null, "The SPINE datagram has to reach the other node.");

        }

        #endregion

        #region TheBiggerSKI_KeepsTheMostRecentConnection(FirstRole, SecondRole)

        /// <summary>
        /// SHIP TS 1.0.1, chapter 12.2.2: the node with the bigger SKI keeps the
        /// most recent connection and closes the other one, whoever has opened
        /// which.
        /// </summary>
        [Test]
        public async Task TheBiggerSKI_KeepsTheMostRecentConnection([Values] SHIPRoles FirstRole,
                                                                    [Values] SHIPRoles SecondRole)
        {

            var node          = Node(highSKI, AutoAccept: true);
            var disconnected  = 0;

            node.OnDisconnected += (_, _, _) => disconnected++;

            var first         = new RecordingTransport(wire);
            var second        = new RecordingTransport(wire);

            await Open(node, FirstRole,  lowSKI, first);
            var recent        = await Open(node, SecondRole, lowSKI, second);

            if (SecondRole == SHIPRoles.Server)
                await recent!.ReceiveAsync(new SHIPInitMessage().ToByteArray());

            Assert.Multiple(() => {
                Assert.That(first. IsClosed,   Is.True);
                Assert.That(second.IsClosed,   Is.False);
                Assert.That(node.Connections,  Is.EqualTo(new[] { recent }));
                Assert.That(disconnected,      Is.Zero, "The partner is still connected.");
            });

        }

        #endregion

        #region AConnectionThePartnerDropsAtOnce_DoesNotReplaceAnother()

        /// <summary>
        /// ship-go before version 0.7 keeps the connection opened by the bigger
        /// SKI, which is ours. It drops its own one without having said anything,
        /// and if we had closed ours by then, nothing would be left.
        /// </summary>
        [Test]
        public async Task AConnectionThePartnerDropsAtOnce_DoesNotReplaceAnother()
        {

            var node          = Node(highSKI, AutoAccept: true);
            var disconnected  = 0;

            node.OnDisconnected += (_, _, _) => disconnected++;

            var transport     = new RecordingTransport(wire);
            var ours          = await node.ConnectAsync(lowSKI, transport);
            var theirs        = await node.AcceptAsync (lowSKI, new RecordingTransport(wire));

            await theirs!.TransportClosedAsync("ignoring this connection");

            timeProvider.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(50);

            Assert.Multiple(() => {
                Assert.That(transport.IsClosed,  Is.False);
                Assert.That(node.Connections,    Is.EqualTo(new[] { ours }));
                Assert.That(disconnected,        Is.Zero);
            });

        }

        #endregion

        #region AConnectionThePartnerKeepsSilentlyOpen_ReplacesTheOther()

        /// <summary>
        /// The fork of ship-go which evcc maintains says nothing on its second
        /// connection, but waits up to 3 seconds for us to close the first one.
        /// </summary>
        [Test]
        public async Task AConnectionThePartnerKeepsSilentlyOpen_ReplacesTheOther()
        {

            var node       = Node(highSKI, AutoAccept: true);
            var transport  = new RecordingTransport(wire);

            await node.ConnectAsync(lowSKI, transport);
            var theirs     = await node.AcceptAsync(lowSKI, new RecordingTransport(wire));

            Assert.That(transport.IsClosed,        Is.False, "The partner may still drop its new one.");

            timeProvider.Advance(TimeSpan.FromSeconds(1.1));

            Assert.That(() => transport.IsClosed,  Is.True.After(5000, 10));
            Assert.That(node.Connections,          Is.EqualTo(new[] { theirs }));

        }

        #endregion

        #region TheSmallerSKI_LeavesTheDecisionToTheOther(FirstRole, SecondRole)

        /// <summary>
        /// The node with the smaller SKI uses the most recent connection as well,
        /// but closes nothing for 3 seconds: the other one has to decide. Only
        /// when it does not, the older connection is closed here.
        /// </summary>
        [Test]
        public async Task TheSmallerSKI_LeavesTheDecisionToTheOther([Values] SHIPRoles FirstRole,
                                                                    [Values] SHIPRoles SecondRole)
        {

            var node    = Node(lowSKI, AutoAccept: true);

            var first   = new RecordingTransport(wire);
            var second  = new RecordingTransport(wire);

            await Open(node, FirstRole,  highSKI, first);
            var recent  = await Open(node, SecondRole, highSKI, second);

            timeProvider.Advance(TimeSpan.FromSeconds(2.9));

            Assert.Multiple(() => {
                Assert.That(first. IsClosed,   Is.False, "It is not up to us, yet.");
                Assert.That(second.IsClosed,   Is.False);
                Assert.That(node.Connections,  Is.EqualTo(new[] { recent }));
            });

            timeProvider.Advance(TimeSpan.FromSeconds(0.2));

            Assert.That(() => first.IsClosed,  Is.True.After(5000, 10), "The other one did nothing, so it is up to us.");

            Assert.Multiple(() => {
                Assert.That(second.IsClosed,   Is.False);
                Assert.That(node.Connections,  Is.EqualTo(new[] { recent }));
            });

        }

        #endregion

        #region TheSmallerSKI_FollowsTheDecisionForTheOlderConnection()

        /// <summary>
        /// Which connection is the more recent one may look different from the
        /// other end. When the partner closes the one we have just begun to use,
        /// it has kept the other one, and so do we.
        /// </summary>
        [Test]
        public async Task TheSmallerSKI_FollowsTheDecisionForTheOlderConnection()
        {

            var node          = Node(lowSKI, AutoAccept: true);
            var disconnected  = 0;

            node.OnDisconnected += (_, _, _) => disconnected++;

            var first         = new RecordingTransport(wire);
            var older         = await node.AcceptAsync (highSKI, first);
            var recent        = await node.ConnectAsync(highSKI, new RecordingTransport(wire));

            await recent!.TransportClosedAsync("double connection");

            timeProvider.Advance(TimeSpan.FromSeconds(5));
            await Task.Delay(50);

            Assert.Multiple(() => {
                Assert.That(node.Connections,  Is.EqualTo(new[] { older }));
                Assert.That(first.IsClosed,    Is.False, "It is the only one which is left.");
                Assert.That(disconnected,      Is.Zero,  "The partner was connected all the time.");
            });

            await older!.TransportClosedAsync("gone");

            Assert.That(disconnected,          Is.EqualTo(1));

        }

        #endregion

        #region Disconnecting_ClosesBothConnections()

        [Test]
        public async Task Disconnecting_ClosesBothConnections()
        {

            var node          = Node(lowSKI, AutoAccept: true);
            var disconnected  = 0;

            node.OnDisconnected += (_, _, _) => disconnected++;

            var first         = new RecordingTransport(wire);
            var second        = new RecordingTransport(wire);

            await node.AcceptAsync(highSKI, first);
            await node.AcceptAsync(highSKI, second);
            await node.DisconnectAsync(highSKI);

            Assert.Multiple(() => {
                Assert.That(first. IsClosed,   Is.True);
                Assert.That(second.IsClosed,   Is.True);
                Assert.That(node.Connections,  Is.Empty);
                Assert.That(disconnected,      Is.EqualTo(1));
            });

        }

        #endregion

        #region ALostTransport_MakesRoomForTheNextConnection()

        /// <summary>
        /// A partner whose network connection broke comes back. It may well have
        /// the lower SKI, and would then be refused as a double connection for
        /// as long as this node believes in the broken one.
        /// </summary>
        [Test]
        public async Task ALostTransport_MakesRoomForTheNextConnection()
        {

            var node          = Node(highSKI, AutoAccept: true);
            var disconnected  = new List<String?>();

            node.OnDisconnected += (_, _, reason) => disconnected.Add(reason);

            var lost          = await node.AcceptAsync(lowSKI, new RecordingTransport(wire));

            await lost!.TransportClosedAsync("gone");
            await lost!.TransportClosedAsync("gone again");

            Assert.Multiple(() => {
                Assert.That(lost.IsClosed,             Is.True);
                Assert.That(disconnected,              Is.EqualTo(new[] { "gone" }), "The end of a connection is reported once.");
                Assert.That(node.Connections.Count(),  Is.EqualTo(0));
            });

            var next          = await node.AcceptAsync(lowSKI, new RecordingTransport(wire));

            Assert.That(next, Is.Not.Null, "The partner has to be let in again.");

            // Whatever the old one still has to say is not about the new one.
            await lost.CloseAsync();

            Assert.That(node.Connections, Is.EqualTo(new[] { next }));

        }

        #endregion

        #region ConnectingToItself_IsRefused()

        [Test]
        public async Task ConnectingToItself_IsRefused()
        {

            var node       = Node(lowSKI, AutoAccept: true);
            var transport  = new RecordingTransport(wire);

            var connection = await node.ConnectAsync(lowSKI, transport);

            Assert.Multiple(() => {
                Assert.That(connection,       Is.Null);
                Assert.That(transport.IsClosed, Is.True);
            });

        }

        #endregion

        #region UnknownPartner_WithoutPairingListener_IsRejected()

        /// <summary>
        /// A node which neither trusts the communication partner, nor accepts
        /// everybody, nor has anybody who could ask the user, aborts right away
        /// instead of letting the partner wait.
        /// </summary>
        [Test]
        public async Task UnknownPartner_WithoutPairingListener_IsRejected()
        {

            var node       = Node(lowSKI);
            var transport  = new RecordingTransport(wire);

            var connection = await node.AcceptAsync(highSKI, transport);

            await connection!.ReceiveAsync(new SHIPInitMessage().ToByteArray());

            Assert.Multiple(() => {
                Assert.That(transport.LastSent<SHIPHelloMessage>()!.ConnectionHello.Phase,
                            Is.EqualTo(ConnectionHelloPhase.Aborted));
                Assert.That(transport.IsClosed, Is.True);
            });

        }

        #endregion

        #region PairingRequest_IsReportedAndCanBeApproved()

        /// <summary>
        /// An unknown communication partner triggers a pairing request; once the
        /// user approves it, the SKI is trusted and the handshake continues.
        /// </summary>
        [Test]
        public async Task PairingRequest_IsReportedAndCanBeApproved()
        {

            var node        = Node(lowSKI);
            var transport   = new RecordingTransport(wire);

            SKI? requested  = null;
            node.OnPairingRequest += (n, ski) => requested = ski;

            var connection  = await node.AcceptAsync(highSKI, transport);

            await connection!.ReceiveAsync(new SHIPInitMessage().ToByteArray());

            Assert.Multiple(() => {
                Assert.That(requested,                    Is.EqualTo(highSKI));
                Assert.That(node.PairingStateOf(highSKI), Is.EqualTo(SHIPPairingStates.ReceivedPairingRequest));
                Assert.That(transport.LastSent<SHIPHelloMessage>()!.ConnectionHello.Phase,
                            Is.EqualTo(ConnectionHelloPhase.Pending));
            });

            // The communication partner announces that it is ready and waiting.
            await connection.ReceiveAsync(
                      new SHIPHelloMessage(new ConnectionHello(ConnectionHelloPhase.Ready, 60000)).ToByteArray()
                  );

            // The user accepts.
            await node.ApprovePairingAsync(highSKI);

            Assert.Multiple(() => {
                Assert.That(node.TrustStore.IsTrusted(highSKI),  Is.True);
                Assert.That(node.PairingStateOf(highSKI),        Is.EqualTo(SHIPPairingStates.Trusted));
                // Our node has the server role here, so it does not send a
                // proposal but waits for the one of the communication partner.
                Assert.That(connection.State,
                            Is.EqualTo(SHIPMessageExchangeStates.SmeProtHStateServerListenProposal));
            });

        }

        #endregion

        #region RejectPairing_ClosesTheConnection()

        [Test]
        public async Task RejectPairing_ClosesTheConnection()
        {

            var node       = Node(lowSKI, TrustStore: new InMemoryTrustStore([ highSKI ]));
            var transport  = new RecordingTransport(wire);

            await node.AcceptAsync(highSKI, transport);

            await node.RejectPairingAsync(highSKI);

            Assert.Multiple(() => {
                Assert.That(node.TrustStore.IsTrusted(highSKI),  Is.False);
                Assert.That(node.PairingStateOf(highSKI),        Is.EqualTo(SHIPPairingStates.Rejected));
                Assert.That(transport.IsClosed,                  Is.True);
                Assert.That(node.Connections.Count(),            Is.EqualTo(0));
            });

        }

        #endregion

        #region AutoAccept_TrustsAndRemembersThePartner()

        /// <summary>
        /// A device in its pairing mode accepts everybody - and remembers the
        /// decision, so that it stays connected afterwards.
        /// </summary>
        [Test]
        public async Task AutoAccept_TrustsAndRemembersThePartner()
        {

            var node       = Node(lowSKI, AutoAccept: true);
            var transport  = new RecordingTransport(wire);

            var connection = await node.AcceptAsync(highSKI, transport);

            await connection!.ReceiveAsync(new SHIPInitMessage().ToByteArray());

            Assert.Multiple(() => {
                Assert.That(transport.LastSent<SHIPHelloMessage>()!.ConnectionHello.Phase,
                            Is.EqualTo(ConnectionHelloPhase.Ready));
                Assert.That(node.TrustStore.IsTrusted(highSKI), Is.True);
            });

        }

        #endregion

    }

}
