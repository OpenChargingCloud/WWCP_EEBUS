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

using System.Threading.Channels;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.EEBUS.SHIP;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SPINE
{

    /// <summary>
    /// A SPINE device behind a SHIP node: what makes the two of them one EEBUS
    /// device.
    ///
    /// Every SHIP connection becomes a remote device of the SPINE device, under
    /// the subject key identifier which was authenticated during the TLS
    /// handshake, and stops being one when the connection ends - together with
    /// every subscription and every binding it had.
    ///
    /// The datagrams of one partner are processed in the order they arrived, one
    /// after the other, but not on the thread which received them. A SHIP
    /// connection hands a datagram over while it is still holding its own lock,
    /// and what a datagram leads to may be a question back to the same partner:
    /// answered on the receiving thread, it would wait for an answer which only
    /// that thread could receive.
    ///
    /// Once the handshake is complete the partner is discovered: what it is made
    /// of, a subscription to its node management - without which it could not
    /// tell about an entity which comes or goes - and which use cases it
    /// supports. What to do with a partner after that is up to the use cases.
    /// </summary>
    public sealed class SPINEOverSHIP : IAsyncDisposable
    {

        #region (class) Session

        /// <summary>
        /// One SHIP connection and the remote device it stands for.
        /// </summary>
        private sealed class Session : ISPINEWriter
        {

            #region Data

            private readonly SPINEOverSHIP            parent;

            /// <summary>
            /// What arrived, in the order it arrived. Null is not a datagram but
            /// the end of the SHIP handshake, which has its place in that order.
            /// </summary>
            private readonly Channel<JObject?>        inbox       = Channel.CreateUnbounded<JObject?>(
                                                                        new UnboundedChannelOptions {
                                                                            SingleReader = true
                                                                        }
                                                                    );

            private readonly CancellationTokenSource  ended       = new ();

            #endregion

            #region Properties

            public SHIPConnection      Connection      { get; }

            public Task                Completion      { get; private set; } = Task.CompletedTask;

            #endregion

            #region Constructor(s)

            public Session(SPINEOverSHIP   Parent,
                           SHIPConnection  Connection)
            {
                this.parent      = Parent;
                this.Connection  = Connection;
            }

            #endregion


            #region Start(Previous) / End()

            /// <summary>
            /// Attach to the connection.
            /// </summary>
            /// <param name="Previous">The end of an earlier session with the same partner.</param>
            public void Start(Task Previous)
            {

                Connection.OnSPINEDataReceived += (_, datagram) => inbox.Writer.TryWrite(datagram);
                Connection.OnCompleted         += _             => inbox.Writer.TryWrite(null);
                Connection.OnClosed            += (_, _)        => End();

                Completion = Task.Run(() => Run(Previous));

            }

            public void End()
            {
                inbox.Writer.TryComplete();

                // Not "Cancel()": that would run whatever waits for it on this
                // thread, which is inside the lock of the SHIP connection.
                _ = ended.CancelAsync();
            }

            #endregion

            #region (private) Run(Previous)

            private async Task Run(Task Previous)
            {

                // A partner which comes back gets a clean start: its old
                // subscriptions have to be gone before it asks for new ones.
                if (!Previous.IsCompleted)
                {

                    await Previous;

                    // Of two connections to the same partner the other one was
                    // kept, and by now that one has ended as well. This one never
                    // was in use, so there is nobody to be greeted.
                    if (Connection.IsClosed)
                        return;

                }

                SPINERemoteDevice? remoteDevice = null;
                var                discovery    = Task.CompletedTask;

                await foreach (var datagram in inbox.Reader.ReadAllAsync())
                {

                    // Not before the partner has said something: a connection
                    // which fails its handshake never was a SPINE device.
                    remoteDevice ??= parent.Device.AddRemoteDevice(Connection.RemoteSKI.ToString(), this);

                    if (datagram is null)
                    {

                        parent.Raise(() => parent.OnConnected?.Invoke(parent, remoteDevice));

                        if (parent.AutoDiscovery)
                            discovery = Discover(remoteDevice);

                        continue;

                    }

                    try
                    {
                        // Not with a cancellation token of this session: what a
                        // partner said before it left was still said.
                        await parent.Device.ProcessDatagram(datagram, remoteDevice);
                    }
                    catch (Exception e)
                    {
                        // One datagram which could not be processed is no reason
                        // to stop listening to all the others.
                        parent.OnError?.Invoke(parent, remoteDevice, e);
                    }

                }

                if (remoteDevice is null)
                    return;

                await discovery;

                parent.Device.RemoveRemoteDevice(remoteDevice.SKI);

                parent.Raise(() => parent.OnDisconnected?.Invoke(parent, remoteDevice));

            }

            #endregion

            #region (private) Discover(RemoteDevice)

            private async Task Discover(SPINERemoteDevice RemoteDevice)
            {
                try
                {

                    var response = await parent.DiscoverAsync(RemoteDevice, ended.Token);

                    if (!ended.IsCancellationRequested)
                        parent.Raise(() => parent.OnDiscovered?.Invoke(parent, RemoteDevice, response));

                }
                catch (OperationCanceledException) when (ended.IsCancellationRequested)
                {
                    // The partner left while it was being asked.
                }
                catch (Exception e)
                {
                    parent.OnError?.Invoke(parent, RemoteDevice, e);
                }
            }

            #endregion

            #region SendSPINEDatagram(Datagram, CancellationToken = default)

            /// <summary>
            /// A partner which has left is not an error of whoever was about to
            /// tell it something: a notify goes to every subscriber, and the
            /// others still want theirs - and a heartbeat is sent by a timer,
            /// where an exception would end the whole process. Whoever asked a
            /// question learns it from the answer which does not come.
            /// </summary>
            public async Task SendSPINEDatagram(JObject            Datagram,
                                                CancellationToken  CancellationToken   = default)
            {

                if (Connection.IsClosed)
                    return;

                try
                {
                    await Connection.SendSPINEDataAsync(Datagram, CancellationToken);
                }
                catch (Exception e) when (!CancellationToken.IsCancellationRequested)
                {
                    parent.OnError?.Invoke(parent, null, e);
                }

            }

            #endregion

        }

        #endregion

        #region Data

        private readonly Lock                      sessionsLock  = new ();

        private readonly Dictionary<SKI, Session>  sessions      = [];

        private          Boolean                   disposed;

        #endregion

        #region Properties

        /// <summary>
        /// The SHIP node which holds the connections.
        /// </summary>
        public SHIPNode          Node             { get; }

        /// <summary>
        /// The SPINE device behind it.
        /// </summary>
        public SPINELocalDevice  Device           { get; }

        /// <summary>
        /// Whether every partner is discovered as soon as it is connected.
        /// </summary>
        public Boolean           AutoDiscovery    { get; }

        #endregion

        #region Events

        /// <summary>
        /// A partner is connected and can be talked to; nothing is known about
        /// it yet.
        /// </summary>
        public event Action<SPINEOverSHIP, SPINERemoteDevice>?                 OnConnected;

        /// <summary>
        /// The discovery of a partner ended: with everything known, or with the
        /// answer which stopped it.
        /// </summary>
        public event Action<SPINEOverSHIP, SPINERemoteDevice, SPINEResponse>?  OnDiscovered;

        /// <summary>
        /// A partner is gone, and so are its subscriptions and bindings.
        /// </summary>
        public event Action<SPINEOverSHIP, SPINERemoteDevice>?                 OnDisconnected;

        /// <summary>
        /// Processing something of a partner failed with an exception.
        /// </summary>
        public event Action<SPINEOverSHIP, SPINERemoteDevice?, Exception>?     OnError;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Put a SPINE device behind a SHIP node.
        ///
        /// Before the node is connected to anybody: connections which already
        /// exist are not taken over, as what was said on them is gone.
        /// </summary>
        /// <param name="Node">The SHIP node which holds the connections.</param>
        /// <param name="Device">The SPINE device behind it.</param>
        /// <param name="AutoDiscovery">Whether to discover every partner as soon as it is connected.</param>
        public SPINEOverSHIP(SHIPNode          Node,
                             SPINELocalDevice  Device,
                             Boolean           AutoDiscovery   = true)
        {

            this.Node           = Node;
            this.Device         = Device;
            this.AutoDiscovery  = AutoDiscovery;

            Node.OnNewConnection += NewConnection;

        }

        #endregion


        #region DiscoverAsync(RemoteDevice, CancellationToken = default)

        /// <summary>
        /// Ask a partner what it is, to be told when that changes, and which use
        /// cases it supports.
        /// </summary>
        /// <param name="RemoteDevice">The partner.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        /// <returns>The answer of the partner which ended the discovery: its use cases, or the first refusal.</returns>
        public async Task<SPINEResponse> DiscoverAsync(SPINERemoteDevice  RemoteDevice,
                                                       CancellationToken  CancellationToken   = default)
        {

            var discovery     = await Device.NodeManagement.RequestDetailedDiscovery(RemoteDevice, CancellationToken);

            if (discovery.IsError)
                return discovery;

            var subscription  = await Device.NodeManagement.Subscribe(Device.NodeManagement,
                                                                      RemoteDevice.NodeManagement(),
                                                                      CancellationToken);

            if (subscription.IsError)
                return subscription;

            return await Device.NodeManagement.RequestUseCaseData(RemoteDevice, CancellationToken);

        }

        #endregion

        #region (private) NewConnection(Node, Connection)

        private void NewConnection(SHIPNode        Node,
                                   SHIPConnection  Connection)
        {
            lock (sessionsLock)
            {

                if (disposed)
                    return;

                var previous  = sessions.TryGetValue(Connection.RemoteSKI, out var session)
                                    ? session.Completion
                                    : Task.CompletedTask;

                session       = new Session(this, Connection);

                sessions[Connection.RemoteSKI] = session;

                session.Start(previous);

            }
        }

        #endregion

        #region (private) Raise(Event)

        /// <summary>
        /// An event handler which throws must not end the session it is told
        /// about.
        /// </summary>
        private void Raise(Action Event)
        {
            try
            {
                Event();
            }
            catch (Exception e)
            {
                OnError?.Invoke(this, null, e);
            }
        }

        #endregion


        #region DisposeAsync()

        /// <summary>
        /// Take the SPINE device away from the SHIP node again, and wait until
        /// everything which arrived was processed. The SHIP connections are left
        /// alone: they belong to the node.
        /// </summary>
        public async ValueTask DisposeAsync()
        {

            Session[] current;

            lock (sessionsLock)
            {

                disposed  = true;
                current   = [.. sessions.Values];

                sessions.Clear();

            }

            Node.OnNewConnection -= NewConnection;

            foreach (var session in current)
                session.End();

            await Task.WhenAll(current.Select(session => session.Completion));

        }

        #endregion

    }

}
