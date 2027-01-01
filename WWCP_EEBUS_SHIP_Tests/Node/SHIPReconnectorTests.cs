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

using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SHIP.tests
{

    /// <summary>
    /// Tests for staying connected: when another attempt is made, when it is not,
    /// and how long it takes. The network is a list of the calls that were made.
    /// </summary>
    [TestFixture]
    public class SHIPReconnectorTests
    {

        #region Data

        private static readonly SKI       ourSKI       = SKI.Parse("9999999999999999999999999999999999999999");
        private static readonly SKI       partnerSKI   = SKI.Parse("1111111111111111111111111111111111111111");
        private static readonly IPPort    tcpPort      = IPPort.Parse(4712);

        private static readonly TimeSpan  aMoment      = TimeSpan.FromMilliseconds(10);

        private FakeTimeProvider          timeProvider = null!;
        private SHIPWire                  wire         = null!;
        private SHIPNode                  node         = null!;
        private SHIPNode                  partner      = null!;
        private InMemorySHIPDiscovery     discovery    = null!;
        private SHIPReconnector           reconnector  = null!;

        /// <summary>
        /// Whether the partner answers when it is called.
        /// </summary>
        private Boolean                   isReachable;

        /// <summary>
        /// The calls which were made: when, and where to.
        /// </summary>
        private readonly List<(DateTimeOffset Timestamp, String Address)>  calls     = [];

        private readonly List<String>                                      failures  = [];

        #endregion

        #region SetUp

        [SetUp]
        public void SetUp()
        {

            timeProvider  = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero));
            wire          = new SHIPWire();
            isReachable   = true;

            calls.   Clear();
            failures.Clear();

            node          = new SHIPNode(ourSKI,     SHIP_Id.Parse("we"),      new InMemoryTrustStore([ partnerSKI ]), TimeProvider: timeProvider);
            partner       = new SHIPNode(partnerSKI, SHIP_Id.Parse("partner"), new InMemoryTrustStore([ ourSKI     ]), TimeProvider: timeProvider);
            discovery     = new InMemorySHIPDiscovery();

            discovery.StartSearchAsync();

            reconnector   = Reconnector(Call);

        }

        private SHIPReconnector Reconnector(OpenSHIPConnectionDelegate                    OpenConnection,
                                            IReadOnlyList<(TimeSpan Min, TimeSpan Max)>?  Delays   = null)
        {

            var newReconnector = new SHIPReconnector(node, OpenConnection, discovery, Delays);

            newReconnector.OnAttemptFailed += (_, _, reason) => failures.Add(reason);

            return newReconnector;

        }

        #endregion

        #region (private) Call(...) / Connect() / Announce(...)

        private async Task<SHIPConnection?> Call(SKI RemoteSKI, String Hostname, IPPort TCPPort, String? Path)
        {

            calls.Add((timeProvider.GetUtcNow(), $"{Hostname}:{TCPPort}{Path}"));

            return isReachable
                       ? await Connect()
                       : null;

        }

        private async Task<SHIPConnection?> Connect()
        {

            var ours           = new RecordingTransport(wire);
            var theirs         = new RecordingTransport(wire);

            ours.Peer          = await partner.AcceptAsync (ourSKI,     theirs);
            var ourConnection  = await node.   ConnectAsync(partnerSKI, ours);
            theirs.Peer        = ourConnection;

            await wire.DeliverAsync();

            return ourConnection;

        }

        private Task Announce(String Address, UInt16 TCPPort)

            => new InMemorySHIPDiscovery(discovery.SharedNetwork).AnnounceAsync(Service(Address, TCPPort));

        private static SHIPServiceInstance Service(String Address, UInt16 TCPPort)

            => new ("partner",
                    new SHIPServiceTXT(SHIP_Id.Parse("partner"), partnerSKI),
                    TCPPort,
                    Addresses: [ System.Net.IPAddress.Parse(Address) ]);

        private SHIPConnection OurConnection
            => node.Connections.Single();

        #endregion


        #region ALostConnection_IsOpenedAgain()

        [Test]
        public async Task ALostConnection_IsOpenedAgain()
        {

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort, "/ship/");

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            var first = OurConnection;

            Assert.That(first.IsCompleted, Is.True, first.Error);

            // Nobody is called while there is a connection.
            timeProvider.Advance(TimeSpan.FromHours(1));

            Assert.That(calls.Select(call => call.Address), Is.EqualTo(new[] { "station:4712/ship/" }));

            await first.TransportClosedAsync("The cable was pulled.");

            Assert.That(node.Connections, Is.Empty);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.Multiple(() => {
                Assert.That(calls,                      Has.Count.EqualTo(2));
                Assert.That(OurConnection,              Is.Not.SameAs(first));
                Assert.That(OurConnection.IsCompleted,  Is.True, OurConnection.Error);
                Assert.That(failures,                   Is.Empty);
            });

        }

        #endregion

        #region APartnerWhichStaysAway_IsCalledLessAndLessOften()

        /// <summary>
        /// 0 to 3 seconds, 3 to 10, and then 10 to 20 for as long as it takes.
        /// After a complete handshake it begins from the start.
        /// </summary>
        [Test, Repeat(20)]
        public async Task APartnerWhichStaysAway_IsCalledLessAndLessOften()
        {

            void Expect(TimeSpan Min, TimeSpan Max)
            {

                var before   = timeProvider.GetUtcNow();
                var already  = calls.Count;

                while (calls.Count == already && timeProvider.GetUtcNow() - before <= Max)
                    timeProvider.Advance(aMoment);

                Assert.That(calls,                         Has.Count.EqualTo(already + 1));
                Assert.That(calls[^1].Timestamp - before,  Is.InRange(Min, Max + aMoment));

            }

            isReachable = false;

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            Expect(TimeSpan.Zero,             TimeSpan.FromSeconds( 3));
            Expect(TimeSpan.FromSeconds( 3),  TimeSpan.FromSeconds(10));
            Expect(TimeSpan.FromSeconds(10),  TimeSpan.FromSeconds(20));
            Expect(TimeSpan.FromSeconds(10),  TimeSpan.FromSeconds(20));

            Assert.That(failures, Has.Count.EqualTo(4).And.All.Contain("station:4712"));

            isReachable = true;

            Expect(TimeSpan.FromSeconds(10),  TimeSpan.FromSeconds(20));

            Assert.That(OurConnection.IsCompleted, Is.True);

            isReachable = false;

            await OurConnection.TransportClosedAsync();

            Expect(TimeSpan.Zero,             TimeSpan.FromSeconds( 3));

            // The fixture is used for every repetition.
            reconnector.ReleaseAll();
            calls.   Clear();
            failures.Clear();

        }

        #endregion

        #region AConnectionWhichNeverCompletes_CountsAsAFailure()

        /// <summary>
        /// The partner answers, but does not trust us. We are not to call it again
        /// every other second only because its TCP port is open.
        /// </summary>
        [Test]
        public async Task AConnectionWhichNeverCompletes_CountsAsAFailure()
        {

            await partner.TrustStore.DistrustAsync(ourSKI);

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(calls,             Has.Count.EqualTo(1));
            Assert.That(node.Connections,  Is.Empty);

            timeProvider.Advance(TimeSpan.FromSeconds(3) - aMoment);

            Assert.That(calls,             Has.Count.EqualTo(1), "This was as fast as after a connection which had worked.");

            timeProvider.Advance(TimeSpan.FromSeconds(7) + aMoment);

            Assert.That(calls,             Has.Count.EqualTo(2));

        }

        #endregion

        #region WhenThePartnerIsFaster_WeDoNotCall()

        /// <summary>
        /// Both sides want their connection back, and the partner has connected
        /// to us before it was our turn.
        /// </summary>
        [Test]
        public async Task WhenThePartnerIsFaster_WeDoNotCall()
        {

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            var transport = new RecordingTransport(wire);

            await node.AcceptAsync(partnerSKI, transport);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(calls,         Is.Empty);

            // It never said a word, and hangs up: now it is our turn again.
            await OurConnection.TransportClosedAsync();

            timeProvider.Advance(TimeSpan.FromSeconds(20));

            Assert.That(calls,         Has.Count.EqualTo(1));

        }

        #endregion

        #region WhoeverHangsUpOnPurpose_IsNotConnectedAgain(Reject)

        [Test]
        public async Task WhoeverHangsUpOnPurpose_IsNotConnectedAgain([Values] Boolean Reject)
        {

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(OurConnection.IsCompleted, Is.True);

            if (Reject)
                await node.RejectPairingAsync(partnerSKI);
            else
                await node.DisconnectAsync   (partnerSKI);

            timeProvider.Advance(TimeSpan.FromHours(1));

            Assert.Multiple(() => {
                Assert.That(calls,                 Has.Count.EqualTo(1));
                Assert.That(node.Connections,      Is.Empty);
                Assert.That(reconnector.Partners,  Is.Empty);
            });

        }

        #endregion

        #region WhenThePartnerHangsUp_ItIsCalledAgain()

        /// <summary>
        /// A partner which says goodbye may just be restarting.
        /// </summary>
        [Test]
        public async Task WhenThePartnerHangsUp_ItIsCalledAgain([Values] ConnectionCloseReasons Reason)
        {

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            await partner.DisconnectAsync(ourSKI, Reason);
            await wire.DeliverAsync();

            Assert.That(node.Connections,           Is.Empty);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(calls,                      Has.Count.EqualTo(2));
            Assert.That(OurConnection.IsCompleted,  Is.True);

        }

        #endregion

        #region DisconnectingDuringACall_EndsItsConnection()

        /// <summary>
        /// The application changes its mind while we are calling, when there is no
        /// connection yet which it could have closed.
        /// </summary>
        [Test]
        public async Task DisconnectingDuringACall_EndsItsConnection()
        {

            var answer         = new TaskCompletionSource();
            var numberOfCalls  = 0;

            reconnector        = Reconnector(async (_, _, _, _) => {
                                     numberOfCalls++;
                                     await answer.Task;
                                     return await Connect();
                                 });

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(numberOfCalls, Is.EqualTo(1));

            await node.DisconnectAsync(partnerSKI);

            answer.SetResult();

            for (var i = 0; i < 100 && node.Connections.Any(); i++)
                await Task.Delay(10);

            timeProvider.Advance(TimeSpan.FromHours(1));

            Assert.Multiple(() => {
                Assert.That(node.Connections,  Is.Empty);
                Assert.That(numberOfCalls,     Is.EqualTo(1));
            });

        }

        #endregion

        #region ACallNobodyAnswers_IsNotTheLastOne()

        /// <summary>
        /// Somebody accepts the connection and never says anything.
        /// </summary>
        [Test]
        public async Task ACallNobodyAnswers_IsNotTheLastOne()
        {

            var numberOfCalls  = 0;

            reconnector        = Reconnector((_, _, _, _) => {
                                     numberOfCalls++;
                                     return new TaskCompletionSource<SHIPConnection?>().Task;
                                 });

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(numberOfCalls, Is.EqualTo(1));

            timeProvider.Advance(SHIPReconnector.AttemptTimeout);

            // The timeout itself is noticed on another thread.
            for (var i = 0; i < 100 && failures.Count == 0; i++)
                await Task.Delay(10);

            Assert.That(failures,      Has.Count.EqualTo(1));

            timeProvider.Advance(TimeSpan.FromSeconds(10));

            Assert.That(numberOfCalls, Is.EqualTo(2));

        }

        #endregion

        #region APartnerWeDoNotTrust_IsNotCalled()

        [Test]
        public async Task APartnerWeDoNotTrust_IsNotCalled()
        {

            await node.TrustStore.DistrustAsync(partnerSKI);

            reconnector.KeepConnectedTo(partnerSKI, "station", tcpPort);

            timeProvider.Advance(TimeSpan.FromSeconds(3));

            Assert.That(calls,     Is.Empty);
            Assert.That(failures,  Has.Count.EqualTo(1).And.All.Contain("not trusted"));

            await node.ApprovePairingAsync(partnerSKI);

            timeProvider.Advance(TimeSpan.FromSeconds(10));

            Assert.That(calls,                      Has.Count.EqualTo(1));
            Assert.That(OurConnection.IsCompleted,  Is.True);

        }

        #endregion

        #region WithoutAnAddress_ThePartnerIsCalledWhenItIsDiscovered()

        /// <summary>
        /// The address comes from the discovery. The partner says goodbye, and is
        /// back later with another address: that one counts, and what has failed
        /// before does not.
        /// </summary>
        [Test]
        public async Task WithoutAnAddress_ThePartnerIsCalledWhenItIsDiscovered()
        {

            isReachable     = false;

            reconnector.KeepConnectedTo(partnerSKI);

            timeProvider.Advance(TimeSpan.FromHours(1));

            Assert.That(calls, Is.Empty);

            var theirDiscovery = new InMemorySHIPDiscovery(discovery.SharedNetwork);

            await theirDiscovery.AnnounceAsync(Service("192.168.1.5", 4712));

            timeProvider.Advance(TimeSpan.FromSeconds( 3));
            timeProvider.Advance(TimeSpan.FromSeconds(10));
            timeProvider.Advance(TimeSpan.FromSeconds(20));

            Assert.That(calls.Select(call => call.Address), Is.EqualTo(Enumerable.Repeat("192.168.1.5:4712/ship/", 3)));

            await theirDiscovery.UnannounceAsync();

            timeProvider.Advance(TimeSpan.FromHours(1));

            Assert.That(calls, Has.Count.EqualTo(3), "Nobody is there to be called.");

            isReachable     = true;

            await theirDiscovery.AnnounceAsync(Service("192.168.1.6", 4713));

            timeProvider.Advance(TimeSpan.FromSeconds( 3));

            Assert.Multiple(() => {
                Assert.That(calls,                      Has.Count.EqualTo(4));
                Assert.That(calls[^1].Address,          Is.EqualTo("192.168.1.6:4713/ship/"));
                Assert.That(OurConnection.IsCompleted,  Is.True);
            });

        }

        #endregion

        #region TheSameAnnouncementAgain_IsNoReasonToHurry()

        /// <summary>
        /// Announcements are repeated. If each of them began the delays from the
        /// start, they would never grow.
        /// </summary>
        [Test]
        public async Task TheSameAnnouncementAgain_IsNoReasonToHurry()
        {

            isReachable = false;

            await Announce("192.168.1.5", 4712);

            reconnector.KeepConnectedTo(partnerSKI);

            timeProvider.Advance(TimeSpan.FromSeconds( 3));
            timeProvider.Advance(TimeSpan.FromSeconds(10));

            Assert.That(calls, Has.Count.EqualTo(2));

            await Announce("192.168.1.5", 4712);

            timeProvider.Advance(TimeSpan.FromSeconds(10) - aMoment);

            Assert.That(calls, Has.Count.EqualTo(2));

            await Announce("192.168.1.6", 4712);

            timeProvider.Advance(TimeSpan.FromSeconds( 3));

            Assert.That(calls, Has.Count.EqualTo(3));

        }

        #endregion

        #region WithoutDiscovery_TheAddressHasToBeGiven()

        [Test]
        public void WithoutDiscovery_TheAddressHasToBeGiven()
        {
            Assert.That(() => new SHIPReconnector(node, Call).KeepConnectedTo(partnerSKI),
                        Throws.InvalidOperationException);
        }

        #endregion

    }

}
