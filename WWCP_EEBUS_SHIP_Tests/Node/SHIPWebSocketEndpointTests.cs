/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SHIP.tests
{

    /// <summary>
    /// Two SHIP nodes talking to each other over the network: binary WebSocket
    /// frames over TLS with mutual authentication and the sub protocol "ship".
    ///
    /// These tests use real sockets on the loopback interface and therefore run
    /// against the wall clock - unlike the state machine tests. They need no
    /// multicast and no fixed port, so every test run includes them. Only the
    /// one about being reachable for others leaves the loopback interface, for
    /// another address of this machine.
    /// </summary>
    [TestFixture]
    [Category("Loopback")]
    public class SHIPWebSocketEndpointTests
    {

        #region Data

        private X509Certificate2       serverCertificate  = null!;
        private X509Certificate2       clientCertificate  = null!;
        private SKI                    serverSKI;
        private SKI                    clientSKI;

        private SHIPNode               serverNode         = null!;
        private SHIPNode               clientNode         = null!;
        private SHIPWebSocketEndpoint  serverEndpoint     = null!;
        private SHIPWebSocketEndpoint  clientEndpoint     = null!;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void SetUp()
        {

            serverCertificate = SHIPCertificates.GenerateCertificate("EVSE-Server");
            clientCertificate = SHIPCertificates.GenerateCertificate("CEM-Client");

            Assert.That(SHIPCertificates.TryGetSKI(serverCertificate, out serverSKI, out _), Is.True);
            Assert.That(SHIPCertificates.TryGetSKI(clientCertificate, out clientSKI, out _), Is.True);

            // Both nodes know each other, so no user interaction is needed.
            serverNode      = new SHIPNode(serverSKI, SHIP_Id.Parse("evse-0001"), new InMemoryTrustStore([ clientSKI ]));
            clientNode      = new SHIPNode(clientSKI, SHIP_Id.Parse("cem-0001"),  new InMemoryTrustStore([ serverSKI ]));

            // Port 0 lets the operating system choose a free port.
            serverEndpoint  = new SHIPWebSocketEndpoint(serverNode, serverCertificate, IPPort.Parse(0), IPAddress: IPvXAddress.Localhost);
            clientEndpoint  = new SHIPWebSocketEndpoint(clientNode, clientCertificate, IPPort.Parse(0), IPAddress: IPvXAddress.Localhost);

        }

        [TearDown]
        public async Task TearDown()
        {

            if (clientEndpoint is not null)
                await clientEndpoint.ShutdownAsync();

            if (serverEndpoint is not null)
                await serverEndpoint.ShutdownAsync();

            serverCertificate?.Dispose();
            clientCertificate?.Dispose();

        }

        #endregion

        #region (private class) BreakableNetwork

        /// <summary>
        /// A stretch of network between two nodes which can be cut. It forwards
        /// bytes and knows nothing about TLS, so whoever is connected through it
        /// is really connected to the other side.
        /// </summary>
        private sealed class BreakableNetwork : IDisposable
        {

            private readonly TcpListener      listener     = new (System.Net.IPAddress.Loopback, 0);
            private readonly List<TcpClient>  connections  = [];
            private readonly Int32            targetPort;

            public IPPort  TCPPort
                => IPPort.Parse(((System.Net.IPEndPoint) listener.LocalEndpoint).Port);

            public BreakableNetwork(IPPort Target)
            {
                targetPort = Target.ToInt32();
                listener.Start();
                _ = Accept();
            }

            private async Task Accept()
            {
                try
                {
                    while (true)
                    {

                        var client = await listener.AcceptTcpClientAsync();
                        var server = new TcpClient();

                        await server.ConnectAsync("localhost", targetPort);

                        lock (connections)
                            connections.AddRange([ client, server ]);

                        _ = Forward(client, server);
                        _ = Forward(server, client);

                    }
                }
                catch (Exception)
                {
                    // The listener was stopped.
                }
            }

            private static async Task Forward(TcpClient From, TcpClient To)
            {
                try
                {
                    await From.GetStream().CopyToAsync(To.GetStream());
                }
                catch (Exception)
                {
                    // The connection was cut.
                }
            }

            /// <summary>
            /// Cut every connection, without a word to anybody.
            /// </summary>
            public void Break()
            {
                lock (connections)
                {

                    foreach (var connection in connections)
                        connection.Dispose();

                    connections.Clear();

                }
            }

            public void Dispose()
            {
                listener.Stop();
                Break();
            }

        }

        #endregion

        #region (private) WaitFor(Condition, Timeout)

        private static async Task<Boolean> WaitFor(Func<Boolean> Condition,
                                                   TimeSpan?     Timeout   = null)
        {

            var timeout = Timeout ?? TimeSpan.FromSeconds(20);
            var until   = DateTimeOffset.UtcNow + timeout;

            while (DateTimeOffset.UtcNow < until)
            {

                if (Condition())
                    return true;

                await Task.Delay(50);

            }

            return Condition();

        }

        #endregion


        #region TwoNodes_OverTLSWebSocket_CompleteTheHandshake()

        /// <summary>
        /// The complete stack: TLS with mutual authentication, the "ship" sub
        /// protocol, the SHIP handshake, and a SPINE datagram on top.
        /// </summary>
        [Test]
        public async Task TwoNodes_OverTLSWebSocket_CompleteTheHandshake()
        {

            await serverEndpoint.StartAsync();

            SHIPConnection? serverSide = null;
            serverNode.OnConnected += (node, connection) => serverSide = connection;

            var connection = await clientEndpoint.ConnectToAsync(
                                 "localhost",
                                 serverEndpoint.TCPPort
                             );

            Assert.That(connection, Is.Not.Null, "The SHIP connection could not be established.");

            Assert.That(await WaitFor(() => connection!.IsCompleted && serverSide is not null),
                        Is.True,
                        $"The SHIP handshake did not complete: client is in state '{connection!.State}' ({connection.Error}).");

            Assert.Multiple(() => {

                // The identities of both sides come from the TLS handshake.
                Assert.That(connection!.RemoteSKI,     Is.EqualTo(serverSKI));
                Assert.That(serverSide!.RemoteSKI,     Is.EqualTo(clientSKI));

                // The SHIP identifiers were exchanged via the access methods.
                Assert.That(connection!.RemoteSHIPId,  Is.EqualTo(serverNode.SHIPId));
                Assert.That(serverSide!.RemoteSHIPId,  Is.EqualTo(clientNode.SHIPId));

                Assert.That(connection!.Role,          Is.EqualTo(SHIPRoles.Client));
                Assert.That(serverSide!.Role,          Is.EqualTo(SHIPRoles.Server));

            });

        }

        #endregion

        #region AnEndpoint_IsReachableFromTheNetwork()

        /// <summary>
        /// Other devices connect to the address within our mDNS announcement, and
        /// that is never a loopback one. An endpoint which only listens on
        /// "localhost" passes every other test here and is of no use to anybody.
        /// </summary>
        [Test]
        public async Task AnEndpoint_IsReachableFromTheNetwork()
        {

            var address   = NetworkInterface.GetAllNetworkInterfaces().
                                Where         (networkInterface => networkInterface.OperationalStatus    == OperationalStatus.Up &&
                                                                   networkInterface.NetworkInterfaceType != NetworkInterfaceType.Loopback).
                                SelectMany    (networkInterface => networkInterface.GetIPProperties().UnicastAddresses).
                                Select        (unicastAddress   => unicastAddress.Address).
                                FirstOrDefault(ipAddress        => ipAddress.AddressFamily == AddressFamily.InterNetwork);

            if (address is null)
                Assert.Ignore("This machine has no IPv4 address besides its loopback ones.");

            var endpoint  = new SHIPWebSocketEndpoint(serverNode, serverCertificate, IPPort.Parse(0));

            try
            {

                await endpoint.StartAsync();

                var connection = await clientEndpoint.ConnectToAsync(address!.ToString(), endpoint.TCPPort);

                Assert.That(connection, Is.Not.Null, $"Nobody listens on {address}.");
                Assert.That(await WaitFor(() => connection!.IsCompleted), Is.True, connection!.Error);

            }
            finally
            {
                await endpoint.ShutdownAsync();
            }

        }

        #endregion

        #region SPINEDatagram_TravelsOverTheNetwork()

        [Test]
        public async Task SPINEDatagram_TravelsOverTheNetwork()
        {

            await serverEndpoint.StartAsync();

            JObject? received = null;
            serverNode.OnSPINEDataReceived += (node, ski, datagram) => received = datagram;

            var connection = await clientEndpoint.ConnectToAsync("localhost", serverEndpoint.TCPPort);

            Assert.That(connection, Is.Not.Null);
            Assert.That(await WaitFor(() => connection!.IsCompleted), Is.True, connection!.Error);

            var datagram = JObject.Parse(EEBUSJSONTests.StandardJSON);

            await clientNode.SendSPINEDataAsync(serverSKI, datagram);

            Assert.That(await WaitFor(() => received is not null), Is.True, "The SPINE datagram did not arrive.");

            Assert.That(received!.ToString(Newtonsoft.Json.Formatting.None),
                        Is.EqualTo(datagram.ToString(Newtonsoft.Json.Formatting.None)));

        }

        #endregion

        #region ABrokenNetworkConnection_IsNoticedByBothSides()

        /// <summary>
        /// The network layer goes away below the SHIP connection, without a
        /// SHIP close message: both nodes have to notice, or neither could be
        /// connected again.
        /// </summary>
        [Test]
        public async Task ABrokenNetworkConnection_IsNoticedByBothSides()
        {

            await serverEndpoint.StartAsync();

            var clientLost = 0;
            var serverLost = 0;

            clientNode.OnDisconnected += (_, _, _) => Interlocked.Increment(ref clientLost);
            serverNode.OnDisconnected += (_, _, _) => Interlocked.Increment(ref serverLost);

            using var network = new BreakableNetwork(serverEndpoint.TCPPort);

            var connection = await clientEndpoint.ConnectToAsync("localhost", network.TCPPort);

            Assert.That(connection, Is.Not.Null);
            Assert.That(await WaitFor(() => connection!.IsCompleted &&
                                            serverNode.Connections.Any(incoming => incoming.IsCompleted)),
                        Is.True,
                        connection!.Error);

            network.Break();

            Assert.That(await WaitFor(() => clientLost > 0 && serverLost > 0),
                        Is.True,
                        $"Noticed by the client: {clientLost}, by the server: {serverLost}.");

            Assert.Multiple(() => {
                Assert.That(clientLost,              Is.EqualTo(1));
                Assert.That(serverLost,              Is.EqualTo(1));
                Assert.That(clientNode.Connections,  Is.Empty);
                Assert.That(serverNode.Connections,  Is.Empty);
            });

            var again = await clientEndpoint.ConnectToAsync("localhost", network.TCPPort);

            Assert.That(again, Is.Not.Null);
            Assert.That(await WaitFor(() => again!.IsCompleted), Is.True, again!.Error);

        }

        #endregion

        #region ABrokenNetworkConnection_IsOpenedAgainByItself()

        /// <summary>
        /// The same broken network, but this time nobody has to connect again.
        /// </summary>
        [Test]
        public async Task ABrokenNetworkConnection_IsOpenedAgainByItself()
        {

            await serverEndpoint.StartAsync();

            // The delays have tests of their own, which do not have to wait for them.
            clientEndpoint = new SHIPWebSocketEndpoint(
                                 clientNode,
                                 clientCertificate,
                                 IPPort.Parse(0),
                                 IPAddress:        IPvXAddress.Localhost,
                                 ReconnectDelays:  [ (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200)) ]
                             );

            using var network = new BreakableNetwork(serverEndpoint.TCPPort);

            clientEndpoint.Reconnector.KeepConnectedTo(serverSKI, "localhost", network.TCPPort);

            Assert.That(await WaitFor(() => clientNode.Connections.Any(connection => connection.IsCompleted)), Is.True);

            var first = clientNode.Connections.Single();

            network.Break();

            Assert.That(await WaitFor(() => clientNode.Connections.Any(connection => connection.IsCompleted && connection != first)), Is.True);
            Assert.That(first.IsClosed, Is.True);

            // Shutting down is not a connection which was lost.
            await clientEndpoint.ShutdownAsync();

            Assert.That(clientEndpoint.Reconnector.Partners, Is.Empty);
            Assert.That(await WaitFor(() => clientNode.Connections.Any(), TimeSpan.FromSeconds(1)), Is.False);

        }

        #endregion

        #region SomebodyElseAtTheAddress_IsNotAccepted()

        /// <summary>
        /// An address may be given to another device by the time we call it again.
        /// That one is trusted as well, but it is not whom we wanted.
        /// </summary>
        [Test]
        public async Task SomebodyElseAtTheAddress_IsNotAccepted()
        {

            await serverEndpoint.StartAsync();

            var somebody    = SKI.Parse("1234567890123456789012345678901234567890");

            Assert.That(await clientEndpoint.ConnectToAsync("localhost", serverEndpoint.TCPPort, RemoteSKI: somebody),
                        Is.Null);

            Assert.That(clientNode.Connections,  Is.Empty);
            Assert.That(serverNode.Connections,  Is.Empty);

            var connection  = await clientEndpoint.ConnectToAsync("localhost", serverEndpoint.TCPPort, RemoteSKI: serverSKI);

            Assert.That(connection, Is.Not.Null);
            Assert.That(await WaitFor(() => connection!.IsCompleted), Is.True, connection!.Error);

        }

        #endregion

        #region UntrustedNode_IsNotAccepted()

        /// <summary>
        /// A node the server does not know - and for which nobody could ask the
        /// user - has to be rejected instead of being kept waiting.
        /// </summary>
        [Test]
        public async Task UntrustedNode_IsNotAccepted()
        {

            // A server which trusts nobody and has no pairing user interface.
            var lonelyNode      = new SHIPNode(serverSKI, SHIP_Id.Parse("evse-0002"), new InMemoryTrustStore());
            var lonelyEndpoint  = new SHIPWebSocketEndpoint(lonelyNode, serverCertificate, IPPort.Parse(0), IPAddress: IPvXAddress.Localhost);

            try
            {

                await lonelyEndpoint.StartAsync();

                var connection = await clientEndpoint.ConnectToAsync("localhost", lonelyEndpoint.TCPPort);

                Assert.That(connection, Is.Not.Null);

                Assert.That(await WaitFor(() => connection!.State == SHIPMessageExchangeStates.SmeHelloStateRemoteAbortDone ||
                                                connection!.State == SHIPMessageExchangeStates.SmeStateError),
                            Is.True,
                            $"The connection should have been aborted, but is in state '{connection!.State}'.");

                Assert.That(connection!.IsCompleted, Is.False);

            }
            finally
            {
                await lonelyEndpoint.ShutdownAsync();
            }

        }

        #endregion

    }

}
