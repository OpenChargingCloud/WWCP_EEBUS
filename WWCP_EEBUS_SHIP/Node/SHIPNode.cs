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

using System.Collections.Concurrent;

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SHIP
{

    #region (enum) SHIPPairingStates

    /// <summary>
    /// How far the pairing with a communication partner has come
    /// (SHIP TS 1.0.1, chapter 12.3).
    /// </summary>
    public enum SHIPPairingStates
    {

        /// <summary>
        /// The communication partner is unknown.
        /// </summary>
        None,

        /// <summary>
        /// A connection to the communication partner is being established.
        /// </summary>
        Initiated,

        /// <summary>
        /// The communication partner is waiting for our trust decision.
        /// </summary>
        ReceivedPairingRequest,

        /// <summary>
        /// The communication partner is trusted.
        /// </summary>
        Trusted,

        /// <summary>
        /// The communication partner was rejected.
        /// </summary>
        Rejected

    }

    #endregion


    /// <summary>
    /// A SHIP node: it accepts connections of other SHIP nodes, opens
    /// connections to them, and keeps exactly one connection per communication
    /// partner (SHIP TS 1.0.1, chapters 4 and 12.2.2).
    ///
    /// The node is transport agnostic: the WebSocket layer hands an established
    /// transport - together with the SKI authenticated during the TLS handshake -
    /// over to <see cref="AcceptAsync"/> or <see cref="ConnectAsync"/>.
    /// </summary>
    public class SHIPNode
    {

        #region Data

        /// <summary>
        /// The connection to use for each communication partner: the most recent one.
        /// </summary>
        private readonly ConcurrentDictionary<SKI, SHIPConnection>     connections   = new ();

        /// <summary>
        /// Every connection which is not closed yet, the oldest one first. There is
        /// more than one for a communication partner only until a double connection
        /// is resolved.
        /// </summary>
        private readonly Dictionary<SKI, List<SHIPConnection>>         openConnections = [];

        private readonly ConcurrentDictionary<SKI, SHIPPairingStates>  pairingStates = new ();

        /// <summary>
        /// Both partners may open a connection at the same moment, and which of
        /// the two is the more recent one has to be the same for everybody here.
        /// </summary>
        private readonly Lock                                          connectionsLock = new ();

        private readonly ISHIPTrustStore                               trustStore;
        private readonly TimeProvider                                  timeProvider;

        #endregion

        #region Properties

        /// <summary>
        /// The SKI of this SHIP node, taken from its certificate.
        /// </summary>
        public SKI              SKI            { get; }

        /// <summary>
        /// The SHIP identifier of this node, announced within the access methods.
        /// </summary>
        public SHIP_Id          SHIPId         { get; }

        /// <summary>
        /// Whether this node accepts every communication partner without asking
        /// the user - which is what a device does while it is in its pairing mode.
        /// </summary>
        public Boolean          AutoAccept     { get; set; }

        /// <summary>
        /// The timeouts used for all connections of this node.
        /// </summary>
        public SHIPTimeouts     Timeouts       { get; }

        /// <summary>
        /// The SKIs this node trusts.
        /// </summary>
        public ISHIPTrustStore  TrustStore
            => trustStore;

        /// <summary>
        /// All connections of this node, one per communication partner.
        /// </summary>
        public IEnumerable<SHIPConnection> Connections
            => connections.Values;

        /// <summary>
        /// The time provider driving all protocol timers.
        /// </summary>
        internal TimeProvider   TimeProvider
            => timeProvider;

        #endregion

        #region Events

        /// <summary>
        /// A connection to a communication partner exists, but nothing has been
        /// said on it yet.
        ///
        /// This is the moment to attach to the connection itself: a partner may
        /// send SPINE data before the handshake is complete on this side
        /// (implementation guideline § 2.1), which is before
        /// <see cref="OnConnected"/>.
        /// </summary>
        public event Action<SHIPNode, SHIPConnection>?          OnNewConnection;

        /// <summary>
        /// The SHIP handshake with a communication partner completed.
        /// </summary>
        public event Action<SHIPNode, SHIPConnection>?          OnConnected;

        /// <summary>
        /// The connection to a communication partner ended, and there is no other
        /// one: closing the surplus one of a double connection is not reported.
        /// </summary>
        public event Action<SHIPNode, SKI, String?>?            OnDisconnected;

        /// <summary>
        /// A communication partner is waiting for a trust decision of the user.
        /// </summary>
        public event Action<SHIPNode, SKI>?                     OnPairingRequest;

        /// <summary>
        /// A SPINE datagram was received from a communication partner.
        /// </summary>
        public event Action<SHIPNode, SKI, JObject>?            OnSPINEDataReceived;

        /// <summary>
        /// Our side wants the connection to a communication partner to end,
        /// whether there is one at the moment or not.
        /// </summary>
        internal event Action<SKI>?                             OnDisconnectRequested;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create a new SHIP node.
        /// </summary>
        /// <param name="SKI">The SKI of this SHIP node.</param>
        /// <param name="SHIPId">The SHIP identifier of this node.</param>
        /// <param name="TrustStore">The SKIs this node trusts.</param>
        /// <param name="AutoAccept">Whether to accept every communication partner without asking.</param>
        /// <param name="Timeouts">The timeouts used for all connections.</param>
        /// <param name="TimeProvider">The time provider driving all protocol timers.</param>
        public SHIPNode(SKI               SKI,
                        SHIP_Id           SHIPId,
                        ISHIPTrustStore?  TrustStore     = null,
                        Boolean           AutoAccept     = false,
                        SHIPTimeouts?     Timeouts       = null,
                        TimeProvider?     TimeProvider   = null)
        {

            this.SKI           = SKI;
            this.SHIPId        = SHIPId;
            this.trustStore    = TrustStore   ?? new InMemoryTrustStore();
            this.AutoAccept    = AutoAccept;
            this.Timeouts      = Timeouts     ?? SHIPTimeouts.Default;
            this.timeProvider  = TimeProvider ?? System.TimeProvider.System;

        }

        #endregion


        #region ConnectAsync(RemoteSKI, Transport, CancellationToken = default)

        /// <summary>
        /// Use the given outgoing transport for a connection to the communication
        /// partner and start the SHIP handshake.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of the communication partner, as authenticated during the TLS handshake.</param>
        /// <param name="Transport">The established transport.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public Task<SHIPConnection?> ConnectAsync(SKI                RemoteSKI,
                                                  ISHIPTransport     Transport,
                                                  CancellationToken  CancellationToken   = default)

            => StartConnectionAsync(SHIPRoles.Client, RemoteSKI, Transport, null, CancellationToken);


        /// <summary>
        /// The same for a network layer which has to know the connection before
        /// the first frame is sent, or it would not know whom to give the answer.
        /// </summary>
        internal Task<SHIPConnection?> ConnectAsync(SKI                     RemoteSKI,
                                                    ISHIPTransport          Transport,
                                                    Action<SHIPConnection>  BeforeStart,
                                                    CancellationToken       CancellationToken   = default)

            => StartConnectionAsync(SHIPRoles.Client, RemoteSKI, Transport, BeforeStart, CancellationToken);

        #endregion

        #region AcceptAsync (RemoteSKI, Transport, CancellationToken = default)

        /// <summary>
        /// Use the given incoming transport for a connection of the communication
        /// partner and start the SHIP handshake.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of the communication partner, as authenticated during the TLS handshake.</param>
        /// <param name="Transport">The established transport.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public Task<SHIPConnection?> AcceptAsync(SKI                RemoteSKI,
                                                 ISHIPTransport     Transport,
                                                 CancellationToken  CancellationToken   = default)

            => StartConnectionAsync(SHIPRoles.Server, RemoteSKI, Transport, null, CancellationToken);


        /// <summary>
        /// The same for a network layer which has to know the connection before
        /// the first frame arrives.
        /// </summary>
        internal Task<SHIPConnection?> AcceptAsync(SKI                     RemoteSKI,
                                                   ISHIPTransport          Transport,
                                                   Action<SHIPConnection>  BeforeStart,
                                                   CancellationToken       CancellationToken   = default)

            => StartConnectionAsync(SHIPRoles.Server, RemoteSKI, Transport, BeforeStart, CancellationToken);

        #endregion

        #region ResolvesDoubleConnectionsWith(RemoteSKI)

        /// <summary>
        /// Whether it is up to this node to resolve a double connection to the
        /// given communication partner (SHIP TS 1.0.1, chapter 12.2.2).
        ///
        /// The node with the bigger SKI keeps the most recent connection and closes
        /// all others. The other one waits for that, and only cleans up itself when
        /// nothing has happened after 3 seconds. Who has opened which connection
        /// does not matter.
        ///
        /// ship-go before version 0.7 had another rule, and kept the connection
        /// opened by the bigger SKI. Such a partner drops a surplus connection of
        /// its own before it has said anything on it. If we had closed the older
        /// one by then, both would be gone. Therefore an incoming connection only
        /// replaces an older one once the partner has begun the SHIP handshake on
        /// it - or has kept it open for a second without a word: the fork of
        /// evcc does that, and waits for us to close the older one.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of the communication partner.</param>
        public Boolean ResolvesDoubleConnectionsWith(SKI RemoteSKI)

            => SKI > RemoteSKI;

        #endregion


        #region (internal) IsConnectedTo(RemoteSKI)

        /// <summary>
        /// Whether there is a connection to the given communication partner,
        /// however far its handshake has come.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        internal Boolean IsConnectedTo(SKI RemoteSKI)

            => connections.ContainsKey(RemoteSKI);

        #endregion

        #region PairingStateOf   (RemoteSKI)

        /// <summary>
        /// The pairing state of the given communication partner.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        public SHIPPairingStates PairingStateOf(SKI RemoteSKI)

            => trustStore.IsTrusted(RemoteSKI)
                   ? SHIPPairingStates.Trusted
                   : pairingStates.TryGetValue(RemoteSKI, out var state)
                         ? state
                         : SHIPPairingStates.None;

        #endregion

        #region ApprovePairingAsync(RemoteSKI, CancellationToken = default)

        /// <summary>
        /// The user accepted the given communication partner: remember the
        /// decision and continue a connection which is waiting for it.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task ApprovePairingAsync(SKI                RemoteSKI,
                                              CancellationToken  CancellationToken   = default)
        {

            await trustStore.TrustAsync(RemoteSKI);

            pairingStates[RemoteSKI] = SHIPPairingStates.Trusted;

            if (connections.TryGetValue(RemoteSKI, out var connection))
                await connection.ApproveTrustAsync(CancellationToken);

        }

        #endregion

        #region RejectPairingAsync (RemoteSKI, CancellationToken = default)

        /// <summary>
        /// The user rejected the given communication partner: forget the trust
        /// and close a running connection.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task RejectPairingAsync(SKI                RemoteSKI,
                                             CancellationToken  CancellationToken   = default)
        {

            await trustStore.DistrustAsync(RemoteSKI);

            pairingStates[RemoteSKI] = SHIPPairingStates.Rejected;

            OnDisconnectRequested?.Invoke(RemoteSKI);

            foreach (var connection in Forget(RemoteSKI))
                await connection.CloseAsync(ConnectionCloseReasons.RemovedConnection, CancellationToken);

        }

        #endregion

        #region DisconnectAsync    (RemoteSKI, Reason = null, CancellationToken = default)

        /// <summary>
        /// Close the connection to the given communication partner.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        /// <param name="Reason">An optional reason.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task DisconnectAsync(SKI                      RemoteSKI,
                                          ConnectionCloseReasons?  Reason              = null,
                                          CancellationToken        CancellationToken   = default)
        {

            OnDisconnectRequested?.Invoke(RemoteSKI);

            foreach (var connection in Forget(RemoteSKI))
                await connection.CloseAsync(Reason, CancellationToken);

        }

        #endregion

        #region SendSPINEDataAsync (RemoteSKI, Datagram, CancellationToken = default)

        /// <summary>
        /// Send the given SPINE datagram to the given communication partner.
        /// </summary>
        /// <param name="RemoteSKI">The SKI of a communication partner.</param>
        /// <param name="Datagram">A SPINE datagram.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task SendSPINEDataAsync(SKI                RemoteSKI,
                                             JObject            Datagram,
                                             CancellationToken  CancellationToken   = default)
        {

            if (!connections.TryGetValue(RemoteSKI, out var connection))
                throw new InvalidOperationException($"There is no connection to the SHIP node '{RemoteSKI}'!");

            await connection.SendSPINEDataAsync(Datagram, CancellationToken);

        }

        #endregion


        #region (private) Forget(RemoteSKI) / Closed(RemoteSKI, Connection) / RetireAsync(Connection) / RetireLaterAsync(RemoteSKI, Connection)

        /// <summary>
        /// Do not use any connection to the given communication partner any longer,
        /// and return those which have to be closed.
        /// </summary>
        private SHIPConnection[] Forget(SKI RemoteSKI)
        {
            lock (connectionsLock)
            {

                connections.TryRemove(RemoteSKI, out _);

                return openConnections.TryGetValue(RemoteSKI, out var open)
                           ? [.. open]
                           : [];

            }
        }


        /// <summary>
        /// A connection is closed. When it was the one in use and an older one is
        /// still open, the communication partner has decided for that one.
        /// </summary>
        /// <returns>Whether this was the last connection to this communication partner.</returns>
        private Boolean Closed(SKI             RemoteSKI,
                               SHIPConnection  Connection)
        {
            lock (connectionsLock)
            {

                var open = openConnections[RemoteSKI];

                open.Remove(Connection);

                // Only this very connection: by the time an older one has
                // finished closing, another one may have taken its place.
                if (connections.TryRemove(new KeyValuePair<SKI, SHIPConnection>(RemoteSKI, Connection)) && open.Count > 0)
                    connections[RemoteSKI] = open[^1];

                if (open.Count > 0)
                    return false;

                openConnections.Remove(RemoteSKI);

                return true;

            }
        }


        /// <summary>
        /// Close the older one of two connections. Its network connection may be
        /// broken, which must not keep the new one from being used.
        /// </summary>
        private static async Task RetireAsync(SHIPConnection Connection)
        {
            try
            {
                await Connection.RetireAsync();
            }
            catch (Exception)
            {
                // It is closed nevertheless, and has said so.
            }
        }


        /// <summary>
        /// Give the communication partner, which has the bigger SKI, the time to
        /// resolve a double connection, and do it ourselves if it does not.
        /// </summary>
        private async Task RetireLaterAsync(SKI             RemoteSKI,
                                            SHIPConnection  Connection)
        {

            await Task.Delay(Timeouts.DoubleConnection, timeProvider);

            if (!Connection.IsClosed &&
                connections.TryGetValue(RemoteSKI, out var current) &&
                !ReferenceEquals(current, Connection))
            {
                await RetireAsync(Connection);
            }

        }

        #endregion

        #region (private) StartConnectionAsync(Role, RemoteSKI, Transport, BeforeStart, CancellationToken)

        private async Task<SHIPConnection?> StartConnectionAsync(SHIPRoles                Role,
                                                                 SKI                      RemoteSKI,
                                                                 ISHIPTransport           Transport,
                                                                 Action<SHIPConnection>?  BeforeStart,
                                                                 CancellationToken        CancellationToken)
        {

            // A SHIP node must never talk to itself.
            if (RemoteSKI == SKI)
            {
                await Transport.CloseAsync("A SHIP node cannot connect to itself!", CancellationToken);
                return null;
            }

            var connection = new SHIPConnection(
                                 Role,
                                 RemoteSKI,
                                 SHIPId,
                                 Transport,
                                 new NodeTrustProvider(this, RemoteSKI),
                                 Timeouts,
                                 timeProvider
                             );

            connection.OnCompleted          += completedConnection => {
                pairingStates[RemoteSKI] = SHIPPairingStates.Trusted;
                OnConnected?.Invoke(this, completedConnection);
            };

            connection.OnSPINEDataReceived  += (_, datagram) => OnSPINEDataReceived?.Invoke(this, RemoteSKI, datagram);

            connection.OnClosed             += (closedConnection, reason) => {
                if (Closed(RemoteSKI, closedConnection))
                    OnDisconnected?.Invoke(this, RemoteSKI, reason);
            };

            #region Double connections, chapter 12.2.2

            SHIPConnection[] olderConnections;

            lock (connectionsLock)
            {

                if (!openConnections.TryGetValue(RemoteSKI, out var open))
                    openConnections[RemoteSKI] = open = [];

                olderConnections        = [.. open];
                connections[RemoteSKI]  = connection;

                open.Add(connection);

            }

            // Nobody waits for the older ones to be gone.
            void RetireOlderConnections()
            {
                foreach (var olderConnection in olderConnections)
                    _ = RetireAsync(olderConnection);
            }

            if (!ResolvesDoubleConnectionsWith(RemoteSKI))
                foreach (var olderConnection in olderConnections)
                    _ = RetireLaterAsync(RemoteSKI, olderConnection);

            else if (Role == SHIPRoles.Client)
                RetireOlderConnections();

            else if (olderConnections.Length > 0)
            {

                connection.OnStateChanged += (_, state) => {
                    if (state is SHIPMessageExchangeStates.SmeHelloState)
                        RetireOlderConnections();
                };

                _ = RetireOlderConnectionsAfterGrace();

                async Task RetireOlderConnectionsAfterGrace()
                {

                    await Task.Delay(Timeouts.DoubleConnectionGrace, timeProvider);

                    if (!connection.IsClosed)
                        RetireOlderConnections();

                }

            }

            #endregion

            if (PairingStateOf(RemoteSKI) == SHIPPairingStates.None)
                pairingStates[RemoteSKI] = SHIPPairingStates.Initiated;

            BeforeStart?.    Invoke(connection);
            OnNewConnection?.Invoke(this, connection);

            await connection.StartAsync(CancellationToken);

            return connection;

        }

        #endregion

        #region (private class) NodeTrustProvider

        /// <summary>
        /// Answers the trust questions of a connection out of the trust store,
        /// the auto accept mode and the pairing state of the node.
        /// </summary>
        private class NodeTrustProvider(SHIPNode  Node,
                                        SKI       RemoteSKI) : ISHIPTrustProvider
        {

            public Boolean IsTrusted(SKI SKI)
            {

                if (Node.trustStore.IsTrusted(SKI))
                    return true;

                // A device in its pairing mode accepts everybody - which is the
                // only way an initial pairing can happen without a user interface.
                if (Node.AutoAccept)
                {
                    _ = Node.trustStore.TrustAsync(SKI);
                    return true;
                }

                return false;

            }

            public Boolean AllowWaitingForTrust(SKI SKI)
            {

                if (Node.PairingStateOf(SKI) == SHIPPairingStates.Rejected)
                    return false;

                // Tell the application that somebody is waiting; without anybody
                // listening there is no point in waiting at all.
                var onPairingRequest = Node.OnPairingRequest;

                if (onPairingRequest is null)
                    return false;

                if (Node.PairingStateOf(SKI) != SHIPPairingStates.ReceivedPairingRequest)
                {
                    Node.pairingStates[RemoteSKI] = SHIPPairingStates.ReceivedPairingRequest;
                    onPairingRequest.Invoke(Node, SKI);
                }

                return true;

            }

        }

        #endregion

    }

}
