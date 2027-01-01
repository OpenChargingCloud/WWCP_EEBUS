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

using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.EEBUS.SHIP;
using cloud.charging.open.protocols.EEBUS.SPINE;
using cloud.charging.open.protocols.EEBUS.SPINE.Model;
using cloud.charging.open.protocols.EEBUS.UseCases.LimitationOfPower;
using cloud.charging.open.protocols.EEBUS.UseCases.LPC;

#endregion

namespace cloud.charging.open.protocols.EEBUS.UseCases.tests
{

    /// <summary>
    /// Two complete EEBUS devices on one machine: an energy manager and a
    /// charging station, each a SPINE device behind a SHIP node, talking over
    /// TLS and a WebSocket.
    ///
    /// Everything below the use case is real here, so these tests run against
    /// the wall clock - unlike <see cref="LPCTests"/>, which asserts the same
    /// use case in detail without a network. They stay on the loopback interface
    /// and need no multicast and no fixed port, so every test run includes them.
    /// </summary>
    [TestFixture]
    [Category("Loopback")]
    public class SPINEOverSHIPTests
    {

        #region Data

        /// <summary>
        /// How long the device with the smaller SKI waits for the other one to
        /// resolve a double connection: these sockets are real, and so is the
        /// waiting. That it is 3 seconds otherwise is tested in SHIPNodeTests.
        /// </summary>
        private static readonly TimeSpan  doubleConnection  = TimeSpan.FromMilliseconds(500);

        #endregion

        #region (class) Peer

        /// <summary>
        /// One EEBUS device: certificate, SHIP node, network and SPINE device.
        /// </summary>
        private sealed class Peer : IAsyncDisposable
        {

            public X509Certificate2          Certificate    { get; }
            public SKI                       SKI            { get; }
            public InMemoryTrustStore        TrustStore     { get; } = new ();
            public SHIPNode                  Node           { get; }
            public SHIPWebSocketEndpoint     Endpoint       { get; }
            public SPINELocalDevice          Device         { get; }
            public SPINEOverSHIP             SPINE          { get; }

            public List<SPINERemoteDevice>   Discovered     { get; } = [];
            public List<SPINERemoteDevice>   Disconnected   { get; } = [];
            public List<String>              Errors         { get; } = [];

            public Peer(String          Name,
                        DeviceTypeType  DeviceType)
            {

                Certificate  = SHIPCertificates.GenerateCertificate(Name);

                Assert.That(SHIPCertificates.TryGetSKI(Certificate, out var ski, out var error), Is.True, error);

                SKI          = ski;
                Node         = new SHIPNode(SKI, SHIP_Id.Parse(Name), TrustStore, Timeouts: SHIPTimeouts.Default with { DoubleConnection = doubleConnection });
                Endpoint     = new SHIPWebSocketEndpoint(Node, Certificate, IPPort.Parse(0), IPAddress: IPvXAddress.Localhost);
                Device       = new SPINELocalDevice($"d:_i:19667_{Name}", DeviceType);
                SPINE        = new SPINEOverSHIP(Node, Device);

                SPINE.OnDiscovered    += (_, remoteDevice, response) => {

                    if (response.IsError)
                        lock (Errors)     { Errors.    Add(response.ToString()); }
                    else
                        lock (Discovered) { Discovered.Add(remoteDevice); }

                };

                SPINE.OnDisconnected  += (_, remoteDevice)    => { lock (Disconnected) { Disconnected.Add(remoteDevice);         } };
                SPINE.OnError         += (_, _, exception)    => { lock (Errors)       { Errors.      Add(exception.ToString()); } };

            }

            public async ValueTask DisposeAsync()
            {
                await Endpoint.ShutdownAsync();
                await SPINE.   DisposeAsync();
                Certificate.Dispose();
            }

        }

        #endregion

        #region Data

        private Peer                    hems      = null!;
        private Peer                    evse      = null!;

        private LPCEnergyGuard          guard     = null!;
        private LPCControllableSystem   system    = null!;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task SetUp()
        {

            hems    = new Peer("HEMS", DeviceTypeType.EnergyManagementSystem);
            evse    = new Peer("EVSE", DeviceTypeType.ChargingStation);

            await hems.TrustStore.TrustAsync(evse.SKI);
            await evse.TrustStore.TrustAsync(hems.SKI);

            guard   = new LPCEnergyGuard       (hems.Device.AddEntity(EntityTypeType.CEM));
            system  = new LPCControllableSystem(evse.Device.AddEntity(EntityTypeType.EVSE)) {
                          FailsafeLimit            = 4200,
                          FailsafeDurationMinimum  = TimeSpan.FromHours(2),
                          ConsumptionNominalMax    = 11000
                      };

            await guard. Register();
            await system.Register();

            await evse.Endpoint.StartAsync();

        }

        [TearDown]
        public async Task TearDown()
        {

            guard. Heartbeat.Dispose();
            system.Heartbeat.Dispose();

            await hems.DisposeAsync();
            await evse.DisposeAsync();

        }

        #endregion

        #region (private) Eventually(Condition, What) / Connect(Times = 1)

        private static async Task Eventually(Func<Boolean>  Condition,
                                             Func<String>   What)
        {

            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);

            while (!Condition())
            {

                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail(What());

                await Task.Delay(20);

            }

        }

        private async Task<SHIPConnection> Connect(Int32 Times = 1)
        {

            var connection = await hems.Endpoint.ConnectToAsync("localhost", evse.Endpoint.TCPPort);

            Assert.That(connection, Is.Not.Null, "The SHIP connection could not be established.");

            await Eventually(() => hems.Discovered.Count == Times &&
                                   evse.Discovered.Count == Times,
                             () => $"The two devices did not discover each other: SHIP is in state '{connection!.State}' ({connection.Error}), " +
                             String.Join(", ", hems.Errors.Concat(evse.Errors)));

            return connection!;

        }

        #endregion


        #region TwoDevices_DiscoverEachOther()

        /// <summary>
        /// Nobody asks for anything here: connecting is enough for both sides to
        /// know what the other one is and which use case it supports.
        /// </summary>
        [Test]
        public async Task TwoDevices_DiscoverEachOther()
        {

            await Connect();

            var evseSeenByHEMS = hems.Device.RemoteDeviceForSKI(evse.SKI.ToString());
            var hemsSeenByEVSE = evse.Device.RemoteDeviceForSKI(hems.SKI.ToString());

            Assert.Multiple(() => {

                Assert.That(evseSeenByHEMS?.DeviceAddress,   Is.EqualTo(evse.Device.DeviceAddress));
                Assert.That(hemsSeenByEVSE?.DeviceAddress,   Is.EqualTo(hems.Device.DeviceAddress));

                Assert.That(guard. PartnerFor(evseSeenByHEMS!.Entity([ 1 ])!)?.Scenarios,  Is.EquivalentTo(new UInt32[] { 1, 2, 3, 4 }));
                Assert.That(system.PartnerFor(hemsSeenByEVSE!.Entity([ 1 ])!)?.Scenarios,  Is.EquivalentTo(new UInt32[] { 1, 2, 3, 4 }));

                // Both want to hear about entities which come and go.
                Assert.That(hems.Device.Subscriptions.Has(evse.Device.NodeManagement.Address, hems.Device.NodeManagement.Address),  Is.True);
                Assert.That(evse.Device.Subscriptions.Has(hems.Device.NodeManagement.Address, evse.Device.NodeManagement.Address),  Is.True);

                Assert.That(hems.Errors.Concat(evse.Errors), Is.Empty);

            });

        }

        #endregion

        #region TheEnergyManager_LimitsTheChargingStation()

        /// <summary>
        /// The whole chain: a heartbeat keeps the charging station out of its
        /// failsafe state, and a limit written on one side is the limit in force
        /// on the other.
        /// </summary>
        [Test]
        public async Task TheEnergyManager_LimitsTheChargingStation()
        {

            await Connect();

            var cs = hems.Device.RemoteDeviceForSKI(evse.SKI.ToString())!.Entity([ 1 ])!;
            var eg = evse.Device.RemoteDeviceForSKI(hems.SKI.ToString())!.Entity([ 1 ])!;

            Assert.That((await new UseCaseFeature(FeatureTypeType.DeviceDiagnosis, system.Entity, eg).Subscribe()).IsError, Is.False);
            Assert.That((await guard.LoadControlOf(cs).Subscribe()).IsError,                                                  Is.False);
            Assert.That((await guard.LoadControlOf(cs).Bind()).     IsError,                                                  Is.False);

            await guard.StartHeartbeat();

            await Eventually(() => system.StateMachine.LastHeartbeat.HasValue,
                             () => "The heartbeat of the energy manager did not arrive.");

            var response = await guard.WriteConsumptionLimit(cs, 6000, IsActive: true, Duration: TimeSpan.FromHours(1));

            Assert.Multiple(() => {
                Assert.That(response.IsError,                  Is.False, response.ToString());
                Assert.That(system.ConsumptionLimit.Value,     Is.EqualTo(6000));
                Assert.That(system.ConsumptionLimit.IsActive,  Is.True);
                Assert.That(system.StateMachine.State,         Is.EqualTo(PowerLimitationState.Limited));
                Assert.That(hems.Errors.Concat(evse.Errors),   Is.Empty);
            });

        }

        #endregion

        #region APartnerWhichComesBack_StartsAgainFromNothing()

        /// <summary>
        /// A partner which leaves takes its subscriptions with it, on both sides
        /// - and the same partner can connect again and is discovered again.
        /// </summary>
        [Test]
        public async Task APartnerWhichComesBack_StartsAgainFromNothing()
        {

            await Connect();

            await hems.Node.DisconnectAsync(evse.SKI);

            await Eventually(() => hems.Disconnected.Count == 1 && evse.Disconnected.Count == 1,
                             () => "Not both sides noticed the end of the connection.");

            Assert.Multiple(() => {
                Assert.That(hems.Device.RemoteDevices,  Is.Empty);
                Assert.That(evse.Device.RemoteDevices,  Is.Empty);
                Assert.That(evse.Device.Subscriptions.Has(hems.Device.NodeManagement.Address, evse.Device.NodeManagement.Address), Is.False);
                Assert.That(evse.Node.Connections,      Is.Empty);
            });

            await Connect(Times: 2);

            Assert.That(hems.Errors.Concat(evse.Errors), Is.Empty);

        }

        #endregion

        #region BothConnectToEachOther_AndOneConnectionIsLeft(AtTheSameTime)

        /// <summary>
        /// Both devices connect to each other, one after the other or at the same
        /// time. Whichever connection is kept, it is the same one on both sides,
        /// and the two know each other through it.
        /// </summary>
        [Test]
        [Repeat(3)]
        public async Task BothConnectToEachOther_AndOneConnectionIsLeft([Values] Boolean AtTheSameTime)
        {

            await hems.Endpoint.StartAsync();

            if (AtTheSameTime)
                await Task.WhenAll(
                          hems.Endpoint.ConnectToAsync("localhost", evse.Endpoint.TCPPort),
                          evse.Endpoint.ConnectToAsync("localhost", hems.Endpoint.TCPPort)
                      );

            else
            {
                await Connect();
                await evse.Endpoint.ConnectToAsync("localhost", hems.Endpoint.TCPPort);
            }

            Boolean OneIsLeft()

                => hems.Node.Connections.ToArray() is [ { IsCompleted: true } ours   ] &&
                   evse.Node.Connections.ToArray() is [ { IsCompleted: true } theirs ] &&
                   ours.Role != theirs.Role                                            &&
                   hems.Device.RemoteDeviceForSKI(evse.SKI.ToString())?.Entity([ 1 ]) is not null &&
                   evse.Device.RemoteDeviceForSKI(hems.SKI.ToString())?.Entity([ 1 ]) is not null;

            String State()

                => $"HEMS: {String.Join(", ", hems.Node.Connections.Select(connection => $"{connection.Role} {connection.State}"))}; " +
                   $"EVSE: {String.Join(", ", evse.Node.Connections.Select(connection => $"{connection.Role} {connection.State}"))}";

            await Eventually(OneIsLeft, () => $"There is no common connection. {State()}");

            // Longer than the one with the smaller SKI waits for the other.
            await Task.Delay(2 * doubleConnection);

            Assert.That(OneIsLeft(), Is.True, $"It did not stay that way. {State()}");

        }

        #endregion

    }

}
