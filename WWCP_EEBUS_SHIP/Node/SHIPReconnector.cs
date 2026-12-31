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

using org.GraphDefined.Vanaheimr.Hermod;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SHIP
{

    /// <summary>
    /// Opens a single SHIP connection to the given address, and only to the SHIP
    /// node with the given SKI.
    /// </summary>
    /// <param name="RemoteSKI">The SKI the communication partner has to have.</param>
    /// <param name="Hostname">The host name or IP address of the communication partner.</param>
    /// <param name="TCPPort">The TCP port of the communication partner.</param>
    /// <param name="Path">The path of its SHIP WebSocket endpoint.</param>
    /// <returns>The connection, or null when nobody could be reached there.</returns>
    public delegate Task<SHIPConnection?> OpenSHIPConnectionDelegate(SKI      RemoteSKI,
                                                                     String   Hostname,
                                                                     IPPort   TCPPort,
                                                                     String?  Path);


    /// <summary>
    /// Keeps a SHIP node connected to the communication partners it was told to:
    /// when a connection is lost it opens another one, and it does not give up
    /// when the partner stays away.
    ///
    /// SHIP leaves open how long to wait between two attempts, so this does what
    /// ship-go does: a random time out of a range, which grows with every attempt
    /// that fails. It is random because both sides lose a connection at the same
    /// moment, and would otherwise come back at the same moment as well.
    ///
    /// Only a communication partner which is trusted is called. Whoever closes a
    /// connection on purpose, by <see cref="SHIPNode.DisconnectAsync"/> or
    /// <see cref="SHIPNode.RejectPairingAsync"/>, does not want it back: this
    /// ends keeping it, until <see cref="KeepConnectedTo(SKI)"/> is called again.
    /// A partner which closes the connection is called again whatever its reason
    /// was, as it may just be restarting.
    /// </summary>
    public class SHIPReconnector
    {

        #region (private class) Partner

        private sealed class Partner(SKI SKI)
        {

            public SKI                   SKI            { get; }      = SKI;

            /// <summary>
            /// Where the communication partner is, when we were told.
            /// </summary>
            public Address?              Configured     { get; set; }

            /// <summary>
            /// Where the communication partner says it is.
            /// </summary>
            public SHIPServiceInstance?  Discovered     { get; set; }

            /// <summary>
            /// How many attempts there were since the last complete handshake.
            /// </summary>
            public Int32                 Attempts       { get; set; }

            /// <summary>
            /// The next attempt.
            /// </summary>
            public ITimer?               Timer          { get; set; }

            /// <summary>
            /// Whether an attempt is under way.
            /// </summary>
            public Boolean               IsConnecting   { get; set; }

            /// <summary>
            /// Whether nobody wants this connection any longer.
            /// </summary>
            public Boolean               IsReleased     { get; set; }


            public Address[] Addresses
            {
                get
                {

                    var addresses = new List<Address>();

                    if (Configured is not null)
                        addresses.Add(Configured);

                    if (Discovered is not null)
                        addresses.AddRange(AddressesOf(Discovered));

                    return [.. addresses.Distinct()];

                }
            }

            public void StopTimer()
            {
                Timer?.Dispose();
                Timer = null;
            }

        }

        private sealed record Address(String   Hostname,
                                      IPPort   TCPPort,
                                      String?  Path);

        #endregion

        #region Data

        /// <summary>
        /// How long to wait before the first, the second, and every further
        /// attempt. These are the values of ship-go.
        /// </summary>
        public static readonly IReadOnlyList<(TimeSpan Min, TimeSpan Max)>  DefaultDelays

            = [
                  (TimeSpan.Zero,             TimeSpan.FromSeconds( 3)),
                  (TimeSpan.FromSeconds( 3),  TimeSpan.FromSeconds(10)),
                  (TimeSpan.FromSeconds(10),  TimeSpan.FromSeconds(20))
              ];

        /// <summary>
        /// How long an attempt may take. A partner which accepts the connection
        /// and then says nothing must not be the end of all further attempts.
        /// </summary>
        public static readonly TimeSpan  AttemptTimeout  = TimeSpan.FromSeconds(30);

        private readonly SHIPNode                                        node;
        private readonly OpenSHIPConnectionDelegate                      openConnection;
        private readonly ISHIPDiscovery?                                 discovery;
        private readonly IReadOnlyList<(TimeSpan Min, TimeSpan Max)>     delays;
        private readonly TimeProvider                                    timeProvider;

        private readonly Dictionary<SKI, Partner>                        partners      = [];
        private readonly Lock                                            partnersLock  = new ();

        #endregion

        #region Properties

        /// <summary>
        /// The communication partners the node is kept connected to.
        /// </summary>
        public IEnumerable<SKI> Partners
        {
            get
            {
                lock (partnersLock)
                {
                    return [.. partners.Keys];
                }
            }
        }

        #endregion

        #region Events

        /// <summary>
        /// An attempt to connect to a communication partner failed. There will be
        /// another one.
        /// </summary>
        public event Action<SHIPReconnector, SKI, String>?  OnAttemptFailed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Keep the given SHIP node connected.
        /// </summary>
        /// <param name="Node">The SHIP node.</param>
        /// <param name="OpenConnection">How to open a connection.</param>
        /// <param name="Discovery">Where to learn the addresses of communication partners from. Whoever has started it stops it.</param>
        /// <param name="Delays">How long to wait before the first, the second, ... attempt. The last entry is used for all further ones.</param>
        public SHIPReconnector(SHIPNode                                     Node,
                               OpenSHIPConnectionDelegate                   OpenConnection,
                               ISHIPDiscovery?                              Discovery   = null,
                               IReadOnlyList<(TimeSpan Min, TimeSpan Max)>? Delays      = null)
        {

            if (Delays is not null && (Delays.Count == 0 || Delays.Any(delay => delay.Min < TimeSpan.Zero || delay.Max < delay.Min)))
                throw new ArgumentException("There has to be a delay, and none may end before it begins.", nameof(Delays));

            this.node            = Node;
            this.openConnection  = OpenConnection;
            this.discovery       = Discovery;
            this.delays          = Delays ?? DefaultDelays;
            this.timeProvider    = Node.TimeProvider;

            Node.OnConnected            += (_, connection)   => Connected   (connection.RemoteSKI);
            Node.OnDisconnected         += (_, remoteSKI, _) => Disconnected(remoteSKI);
            Node.OnDisconnectRequested  += Release;

        }

        #endregion


        #region KeepConnectedTo(RemoteSKI, Hostname, TCPPort, Path = null)

        /// <summary>
        /// Connect to the given communication partner, and again whenever the
        /// connection is lost. The first attempt is delayed like all others.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of the communication partner. Nobody else is accepted at the given address.</param>
        /// <param name="Hostname">The host name or IP address of the communication partner.</param>
        /// <param name="TCPPort">The TCP port of the communication partner.</param>
        /// <param name="Path">The path of its SHIP WebSocket endpoint.</param>
        public void KeepConnectedTo(SKI      RemoteSKI,
                                    String   Hostname,
                                    IPPort   TCPPort,
                                    String?  Path   = null)

            => Keep(RemoteSKI, new Address(Hostname, TCPPort, Path));

        #endregion

        #region KeepConnectedTo(RemoteSKI)

        /// <summary>
        /// Connect to the given communication partner as soon as it is discovered,
        /// and again whenever the connection is lost.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of the communication partner.</param>
        public void KeepConnectedTo(SKI RemoteSKI)
        {

            if (discovery is null)
                throw new InvalidOperationException("Without a discovery the address of the communication partner has to be given!");

            Keep(RemoteSKI, null);

        }

        #endregion

        #region Release(RemoteSKI) / ReleaseAll()

        /// <summary>
        /// Do not connect to the given communication partner any more. A
        /// connection which exists stays.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        public void Release(SKI RemoteSKI)
        {
            lock (partnersLock)
            {

                if (!partners.Remove(RemoteSKI, out var partner))
                    return;

                partner.IsReleased = true;
                partner.StopTimer();

                if (partners.Count == 0 && discovery is not null)
                {
                    discovery.OnServiceDiscovered  -= Discovered;
                    discovery.OnServiceLost        -= Lost;
                }

            }
        }


        /// <summary>
        /// Do not connect to anybody any more.
        /// </summary>
        public void ReleaseAll()
        {
            foreach (var remoteSKI in Partners)
                Release(remoteSKI);
        }

        #endregion


        #region (private) Keep(RemoteSKI, Configured)

        private void Keep(SKI       RemoteSKI,
                          Address?  Configured)
        {

            if (RemoteSKI == node.SKI)
                throw new ArgumentException("A SHIP node cannot connect to itself!", nameof(RemoteSKI));

            lock (partnersLock)
            {

                if (partners.Count == 0 && discovery is not null)
                {
                    discovery.OnServiceDiscovered  += Discovered;
                    discovery.OnServiceLost        += Lost;
                }

                if (!partners.TryGetValue(RemoteSKI, out var partner))
                    partners[RemoteSKI] = partner = new Partner(RemoteSKI);

                partner.Configured   = Configured ?? partner.Configured;
                partner.Discovered ??= discovery?.DiscoveredServices.FirstOrDefault(service => service.SKI == RemoteSKI);

                ScheduleAttempt(partner);

            }

        }

        #endregion

        #region (private) AddressesOf(Service)

        private static IEnumerable<Address> AddressesOf(SHIPServiceInstance Service)
        {

            var tcpPort  = IPPort.Parse(Service.Port);
            var path     = Service.TXT.Path.StartsWith('/') ? Service.TXT.Path : "/" + Service.TXT.Path;

            foreach (var address in Service.Addresses)
                yield return new Address(
                                 address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                                     ? $"[{address}]"
                                     : address.ToString(),
                                 tcpPort,
                                 path
                             );

            if (!Service.Addresses.Any() && Service.HostName is not null)
                yield return new Address(Service.HostName, tcpPort, path);

        }

        #endregion

        #region (private) Connected(RemoteSKI) / Disconnected(RemoteSKI)

        private void Connected(SKI RemoteSKI)
        {
            lock (partnersLock)
            {
                if (partners.TryGetValue(RemoteSKI, out var partner))
                {
                    partner.Attempts = 0;
                    partner.StopTimer();
                }
            }
        }

        private void Disconnected(SKI RemoteSKI)
        {
            lock (partnersLock)
            {
                if (partners.TryGetValue(RemoteSKI, out var partner))
                    ScheduleAttempt(partner);
            }
        }

        #endregion

        #region (private) Discovered(Service) / Lost(Service)

        /// <summary>
        /// A communication partner says where it is. When it was gone or has moved
        /// it is there right now, and there is no reason to let it wait for what
        /// failed before. The same announcement once more says nothing new.
        /// </summary>
        private void Discovered(SHIPServiceInstance Service)
        {
            lock (partnersLock)
            {

                if (!partners.TryGetValue(Service.SKI, out var partner))
                    return;

                var isNews          = partner.Discovered is null ||
                                     !AddressesOf(Service).ToHashSet().SetEquals(AddressesOf(partner.Discovered));

                partner.Discovered  = Service;

                if (isNews)
                {
                    partner.Attempts = 0;
                    partner.StopTimer();
                    ScheduleAttempt(partner);
                }

            }
        }


        /// <summary>
        /// A communication partner said goodbye. Unless we were told its address,
        /// there is nobody to call until it is back.
        /// </summary>
        private void Lost(SHIPServiceInstance Service)
        {
            lock (partnersLock)
            {

                if (!partners.TryGetValue(Service.SKI, out var partner))
                    return;

                partner.Discovered = null;

                if (partner.Configured is null)
                    partner.StopTimer();

            }
        }

        #endregion

        #region (private) ScheduleAttempt(Partner)

        /// <summary>
        /// Plan the next attempt, if one is needed. Only to be called while
        /// holding the lock.
        /// </summary>
        private void ScheduleAttempt(Partner Partner)
        {

            if (Partner.IsReleased           ||
                Partner.IsConnecting         ||
                Partner.Timer is not null    ||
                node.IsConnectedTo(Partner.SKI) ||
                Partner.Addresses.Length == 0)
            {
                return;
            }

            var (min, max)  = delays[Math.Min(Partner.Attempts, delays.Count - 1)];

            // Never at once: the timer might fire before we have remembered it.
            var delay       = TimeSpan.FromMilliseconds(
                                  Math.Max(1, (min + Random.Shared.NextDouble() * (max - min)).TotalMilliseconds)
                              );

            Partner.Attempts++;

            Partner.Timer   = timeProvider.CreateTimer(
                                  _ => _ = Attempt(Partner),
                                  null,
                                  delay,
                                  Timeout.InfiniteTimeSpan
                              );

        }

        #endregion

        #region (private) Attempt(Partner) / Open(Partner, Address)

        private async Task Attempt(Partner Partner)
        {

            Address[] addresses;

            lock (partnersLock)
            {

                Partner.StopTimer();

                // By now the partner may have connected to us. A connection which
                // comes up while we are calling is a double connection, and the
                // node knows what to do about it.
                if (Partner.IsReleased || Partner.IsConnecting || node.IsConnectedTo(Partner.SKI))
                    return;

                addresses             = Partner.Addresses;
                Partner.IsConnecting  = true;

            }

            var failures = new List<String>();

            if (!node.TrustStore.IsTrusted(Partner.SKI))
                failures.Add("The communication partner is not trusted!");

            else
                foreach (var address in addresses)
                {

                    try
                    {

                        if (await Open(Partner, address).WaitAsync(AttemptTimeout, timeProvider))
                        {
                            failures.Clear();
                            break;
                        }

                        failures.Add($"{address.Hostname}:{address.TCPPort}: no connection");

                    }
                    catch (Exception e)
                    {
                        failures.Add($"{address.Hostname}:{address.TCPPort}: {e.Message}");
                    }

                }

            Boolean isReleased;

            lock (partnersLock)
            {

                Partner.IsConnecting = false;

                // Does nothing when there is a connection now. It may have been
                // opened and closed again: that this address answers does not mean
                // that the handshake succeeds.
                ScheduleAttempt(Partner);

                isReleased = Partner.IsReleased;

            }

            if (failures.Count > 0 && !isReleased)
                OnAttemptFailed?.Invoke(this, Partner.SKI, String.Join(", ", failures));

        }


        private async Task<Boolean> Open(Partner  Partner,
                                         Address  Address)
        {

            var connection = await openConnection(
                                       Partner.SKI,
                                       Address.Hostname,
                                       Address.TCPPort,
                                       Address.Path
                                   );

            if (connection is null)
                return false;

            // Released while we were calling, and there was no connection yet
            // which could have been closed.
            if (Partner.IsReleased)
                await connection.CloseAsync();

            return true;

        }

        #endregion

    }

}
