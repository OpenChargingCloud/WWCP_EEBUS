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

using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.protocols.EEBUS.SHIP
{

    #region (enum) SHIPHandshakeTimers

    /// <summary>
    /// Which timer of the SHIP message exchange is currently running
    /// (SHIP TS 1.0.1, chapter 13.4.4.1.3).
    /// </summary>
    public enum SHIPHandshakeTimers
    {

        /// <summary>
        /// No timer is running.
        /// </summary>
        None,

        /// <summary>
        /// The communication partner has to announce its readiness - or request a
        /// prolongation - before this timer expires.
        /// </summary>
        WaitForReady,

        /// <summary>
        /// Local timer to request a prolongation at the communication partner in
        /// time, i.e. before its Wait-For-Ready timer expires.
        /// </summary>
        SendProlongationRequest,

        /// <summary>
        /// Detection of a response timeout on a prolongation request.
        /// </summary>
        ProlongationRequestReply

    }

    #endregion


    /// <summary>
    /// A SHIP connection and its message exchange state machines
    /// (SHIP TS 1.0.1, chapter 13.4).
    ///
    /// The connection drives the whole handshake - connection mode initialisation,
    /// connection data preparation ("Hello"), protocol handshake, PIN verification
    /// and access methods - and afterwards carries SPINE data.
    ///
    /// Everything time dependent runs on the given TimeProvider, so that the
    /// protocol timing can be tested without waiting.
    /// </summary>
    public class SHIPConnection
    {

        #region Data

        private readonly ISHIPTransport      transport;
        private readonly ISHIPTrustProvider  trustProvider;
        private readonly TimeProvider        timeProvider;
        private readonly SemaphoreSlim       processingLock         = new (1, 1);

        private ITimer?                      timer;
        private SHIPHandshakeTimers          runningTimer           = SHIPHandshakeTimers.None;
        private TimeSpan                     lastReceivedWaiting    = TimeSpan.Zero;
        private Boolean                      remoteAnnouncedReady;
        private Boolean                      accessMethodsAnswered;
        private Boolean                      accessMethodsReceived;

        /// <summary>
        /// What the application answered before the connection was allowed to
        /// carry data.
        /// </summary>
        private readonly Queue<JObject>      pendingData            = new ();

        /// <summary>
        /// Guards the step from "answers are queued" to "answers are sent": the
        /// application answers on a thread of its own, and an answer which is
        /// queued just after the queue was emptied would never be sent.
        /// </summary>
        private readonly Lock                pendingDataLock        = new ();

        /// <summary>
        /// Whether the end of this connection was already reported.
        /// </summary>
        private Int32                        closed;

        /// <summary>
        /// Whether this connection is closing its transport right now.
        /// </summary>
        private volatile Boolean             closingTransport;

        #endregion

        #region Properties

        /// <summary>
        /// The role of the local SHIP node within this connection.
        /// </summary>
        public SHIPRoles                  Role                 { get; }

        /// <summary>
        /// The SKI of the communication partner, as authenticated during the TLS handshake.
        /// </summary>
        public SKI                        RemoteSKI            { get; }

        /// <summary>
        /// The SHIP identifier of the local SHIP node, announced within the access methods.
        /// </summary>
        public SHIP_Id                    LocalSHIPId          { get; }

        /// <summary>
        /// The SHIP identifier of the communication partner, learned from its access methods.
        /// </summary>
        public SHIP_Id?                   RemoteSHIPId         { get; private set; }

        /// <summary>
        /// The current state of the message exchange.
        /// </summary>
        public SHIPMessageExchangeStates  State                { get; private set; }
            = SHIPMessageExchangeStates.CmiStateInitStart;

        /// <summary>
        /// The error which ended the handshake, if any.
        /// </summary>
        public String?                    Error                { get; private set; }

        /// <summary>
        /// The timeouts of this connection.
        /// </summary>
        public SHIPTimeouts               Timeouts             { get; }

        /// <summary>
        /// Whether the handshake completed and SPINE data may be exchanged.
        /// </summary>
        public Boolean                    IsCompleted
            => State == SHIPMessageExchangeStates.SmeStateComplete;

        /// <summary>
        /// Whether this connection has ended. The state of the message exchange
        /// stays what it was, so that it can still be told how far it came.
        /// </summary>
        public Boolean                    IsClosed
            => Volatile.Read(ref closed) != 0;

        #endregion

        #region Events

        /// <summary>
        /// The state of the message exchange changed.
        /// </summary>
        public event Action<SHIPConnection, SHIPMessageExchangeStates>?  OnStateChanged;

        /// <summary>
        /// The handshake completed; SPINE data may now be exchanged.
        /// </summary>
        public event Action<SHIPConnection>?                             OnCompleted;

        /// <summary>
        /// SPINE data was received.
        /// </summary>
        public event Action<SHIPConnection, JObject>?                    OnSPINEDataReceived;

        /// <summary>
        /// The connection was closed, optionally with an error. Raised once,
        /// however many reasons there are for a connection to end.
        /// </summary>
        public event Action<SHIPConnection, String?>?                    OnClosed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create a new SHIP connection.
        /// </summary>
        /// <param name="Role">The role of the local SHIP node within this connection.</param>
        /// <param name="RemoteSKI">The SKI of the communication partner.</param>
        /// <param name="LocalSHIPId">The SHIP identifier of the local SHIP node.</param>
        /// <param name="Transport">The underlying transport.</param>
        /// <param name="TrustProvider">Whether and how long to wait for a trust decision.</param>
        /// <param name="Timeouts">The timeouts of the message exchange.</param>
        /// <param name="TimeProvider">The time provider driving all protocol timers.</param>
        public SHIPConnection(SHIPRoles           Role,
                              SKI                 RemoteSKI,
                              SHIP_Id             LocalSHIPId,
                              ISHIPTransport      Transport,
                              ISHIPTrustProvider  TrustProvider,
                              SHIPTimeouts?       Timeouts       = null,
                              TimeProvider?       TimeProvider   = null)
        {

            this.Role           = Role;
            this.RemoteSKI      = RemoteSKI;
            this.LocalSHIPId    = LocalSHIPId;
            this.transport      = Transport;
            this.trustProvider  = TrustProvider;
            this.Timeouts       = Timeouts     ?? SHIPTimeouts.Default;
            this.timeProvider   = TimeProvider ?? System.TimeProvider.System;

        }

        #endregion


        #region StartAsync  (CancellationToken = default)

        /// <summary>
        /// Start the connection mode initialisation (SHIP TS 1.0.1, chapter 13.4.3).
        /// </summary>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task StartAsync(CancellationToken CancellationToken = default)
        {

            await processingLock.WaitAsync(CancellationToken);

            try
            {

                // A more recent connection may have replaced this one already.
                if (IsClosed)
                    return;

                switch (Role)
                {

                    case SHIPRoles.Client:
                        SetState(SHIPMessageExchangeStates.CmiStateClientSend);
                        await SendAsync(new SHIPInitMessage(), CancellationToken);
                        SetState(SHIPMessageExchangeStates.CmiStateClientWait);
                        break;

                    case SHIPRoles.Server:
                        SetState(SHIPMessageExchangeStates.CmiStateServerWait);
                        break;

                }

                StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.CMI);

            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion

        #region ReceiveAsync(Frame, CancellationToken = default)

        /// <summary>
        /// Process an incoming SHIP frame.
        /// </summary>
        /// <param name="Frame">The payload of a received binary WebSocket frame.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task ReceiveAsync(ReadOnlyMemory<Byte>  Frame,
                                       CancellationToken     CancellationToken   = default)
        {

            await processingLock.WaitAsync(CancellationToken);

            try
            {

                if (State is SHIPMessageExchangeStates.SmeStateError)
                    return;

                if (!ASHIPMessage.TryParse(Frame, out var message, out var errorResponse))
                {
                    await RefuseCmiAsync(errorResponse, CancellationToken);
                    return;
                }

                // A communication partner may close the connection at any time
                // (SHIP TS 1.0.1, chapter 13.4.7).
                if (message is SHIPCloseMessage closeMessage)
                {
                    await ProcessCloseAsync(closeMessage, CancellationToken);
                    return;
                }

                switch (State)
                {

                    #region Connection Mode Initialisation, chapter 13.4.3

                    case SHIPMessageExchangeStates.CmiStateClientWait:
                    case SHIPMessageExchangeStates.CmiStateServerWait:
                        {

                            SetState(Role == SHIPRoles.Client
                                         ? SHIPMessageExchangeStates.CmiStateClientEvaluate
                                         : SHIPMessageExchangeStates.CmiStateServerEvaluate);

                            if (message is not SHIPInitMessage)
                            {
                                await RefuseCmiAsync($"Expected a SHIP init message, but received '{message.MessageType}'!", CancellationToken);
                                return;
                            }

                            StopTimer();

                            // The server answers the initialisation of the client.
                            if (Role == SHIPRoles.Server)
                                await SendAsync(new SHIPInitMessage(), CancellationToken);

                            await StartHelloAsync(CancellationToken);

                        }
                        return;

                    #endregion

                    #region Connection Data Preparation ("Hello"), chapter 13.4.4.1

                    case SHIPMessageExchangeStates.SmeHelloStateReadyListen:
                    case SHIPMessageExchangeStates.SmeHelloStatePendingListen:
                        {

                            if (message is not SHIPHelloMessage helloMessage)
                            {
                                await AbortHelloAsync($"Expected a connection hello, but received a different message!", CancellationToken);
                                return;
                            }

                            await ProcessHelloAsync(helloMessage.ConnectionHello, CancellationToken);

                        }
                        return;

                    #endregion

                    #region Protocol Handshake, chapter 13.4.4.2

                    case SHIPMessageExchangeStates.SmeProtHStateServerListenProposal:
                    case SHIPMessageExchangeStates.SmeProtHStateServerListenConfirm:
                    case SHIPMessageExchangeStates.SmeProtHStateClientListenChoice:
                        {
                            await ProcessProtocolHandshakeAsync(message, CancellationToken);
                        }
                        return;

                    #endregion

                    #region PIN verification, chapter 13.4.5

                    case SHIPMessageExchangeStates.SmePinStateCheckListen:
                        {

                            if (message is not SHIPPinStateMessage pinStateMessage)
                            {
                                await FailAsync("Expected a connection PIN state!", CancellationToken);
                                return;
                            }

                            await ProcessPinStateAsync(pinStateMessage.ConnectionPinState, CancellationToken);

                        }
                        return;

                    #endregion

                    #region Access Methods, chapter 13.4.6

                    case SHIPMessageExchangeStates.SmeAccessMethodsRequest:
                        {
                            await ProcessAccessMethodsAsync(message, CancellationToken);
                        }
                        return;

                    #endregion

                    #region Data exchange, chapter 13.4.7

                    case SHIPMessageExchangeStates.SmeStateComplete:
                        {

                            // The access methods are not a phase of the
                            // handshake which is over and done with: either side
                            // may ask at any time while the connection lives
                            // (chapter 13.4.6), and the implementation guideline
                            // § 2.1 requires that such a question is answered
                            // *while* application data keeps flowing. A data
                            // exchange state which only accepts data messages
                            // drops the connection over a perfectly legal
                            // question.
                            if (message is SHIPAccessMethodsRequestMessage or SHIPAccessMethodsMessage)
                            {
                                await ProcessAccessMethodsAsync(message, CancellationToken);
                                return;
                            }

                            if (message is not SHIPDataMessage dataMessage)
                            {
                                await FailAsync($"Expected SHIP data, but received a different message!", CancellationToken);
                                return;
                            }

                            if (dataMessage.Data.Header.ProtocolId != Version.ProtocolId)
                            {
                                await FailAsync($"Unknown protocol identifier '{dataMessage.Data.Header.ProtocolId}'!", CancellationToken);
                                return;
                            }

                            if (dataMessage.Data.Payload is JObject spineDatagram)
                                OnSPINEDataReceived?.Invoke(this, spineDatagram);

                        }
                        return;

                    #endregion

                    default:
                        await FailAsync($"Received a message while being in state '{State}'!", CancellationToken);
                        return;

                }

            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion

        #region TimeoutAsync(CancellationToken = default)

        /// <summary>
        /// The currently running timer expired.
        /// </summary>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task TimeoutAsync(CancellationToken CancellationToken = default)
        {

            await processingLock.WaitAsync(CancellationToken);

            try
            {

                var expiredTimer = runningTimer;
                runningTimer     = SHIPHandshakeTimers.None;

                switch (State)
                {

                    case SHIPMessageExchangeStates.CmiStateClientWait:
                    case SHIPMessageExchangeStates.CmiStateServerWait:
                        await FailAsync("The communication partner did not answer the connection mode initialisation in time!", CancellationToken);
                        return;

                    case SHIPMessageExchangeStates.SmeHelloStateReadyListen:
                        SetState(SHIPMessageExchangeStates.SmeHelloStateReadyTimeout);
                        await AbortHelloAsync("The communication partner did not become ready in time!", CancellationToken);
                        return;

                    case SHIPMessageExchangeStates.SmeHelloStatePendingListen:
                        await HelloPendingTimeoutAsync(expiredTimer, CancellationToken);
                        return;

                    case SHIPMessageExchangeStates.SmeProtHStateServerListenProposal:
                    case SHIPMessageExchangeStates.SmeProtHStateServerListenConfirm:
                    case SHIPMessageExchangeStates.SmeProtHStateClientListenChoice:
                        SetState(SHIPMessageExchangeStates.SmeProtHStateTimeout);
                        await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.Timeout, CancellationToken);
                        return;

                    case SHIPMessageExchangeStates.SmeAccessMethodsRequest:
                        await FailAsync("The communication partner did not answer the access methods request in time!", CancellationToken);
                        return;

                    default:
                        return;

                }

            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion


        #region ApproveTrustAsync(CancellationToken = default)

        /// <summary>
        /// The user accepted the communication partner while this connection was
        /// waiting for a trust decision: announce "ready" and continue the handshake
        /// (SHIP TS 1.0.1, chapter 13.4.4.1).
        ///
        /// A trust decision is an event of the application - the state machine
        /// cannot poll for it, it has to be told.
        /// </summary>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task ApproveTrustAsync(CancellationToken CancellationToken = default)
        {

            await processingLock.WaitAsync(CancellationToken);

            try
            {

                if (State != SHIPMessageExchangeStates.SmeHelloStatePendingListen &&
                    State != SHIPMessageExchangeStates.SmeHelloStatePendingInit)
                {
                    return;
                }

                await SendHelloAsync(ConnectionHelloPhase.Ready, Timeouts.HelloInit, false, CancellationToken);

                // The communication partner announced its readiness while we were
                // still waiting, so the connection data preparation is done.
                if (remoteAnnouncedReady)
                {

                    StopTimer();
                    SetState(SHIPMessageExchangeStates.SmeHelloStateOk);

                    await StartProtocolHandshakeAsync(CancellationToken);

                }

                else
                {
                    SetState(SHIPMessageExchangeStates.SmeHelloStateReadyListen);
                    StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.HelloInit);
                }

            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion

        #region SendSPINEDataAsync(Datagram, CancellationToken = default)

        /// <summary>
        /// Send the given SPINE datagram to the communication partner.
        /// </summary>
        /// <param name="Datagram">A SPINE datagram.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task SendSPINEDataAsync(JObject            Datagram,
                                             CancellationToken  CancellationToken   = default)
        {

            // The application was handed a datagram which arrived during the
            // access methods exchange and answered it. Its answer is not lost
            // and does not throw: it waits for the one state in which SHIP data
            // may be sent, which is a few milliseconds away (chapter 13.4.6,
            // implementation guideline § 2.1).
            lock (pendingDataLock)
            {
                if (State is SHIPMessageExchangeStates.SmeAccessMethodsRequest
                          or SHIPMessageExchangeStates.SmeStateApproved)
                {
                    pendingData.Enqueue(Datagram);
                    return;
                }
            }

            if (!IsCompleted)
                throw new InvalidOperationException($"SPINE data can only be sent after the SHIP handshake completed, but the connection is in state '{State}'!");

            await SendAsync(
                      new SHIPDataMessage(
                          new DataType(
                              new HeaderType(Version.ProtocolId),
                              Datagram
                          )
                      ),
                      CancellationToken
                  );

        }

        #endregion

        #region CloseAsync(Reason = null, CancellationToken = default)

        /// <summary>
        /// Announce the closing of this connection to the communication partner
        /// (SHIP TS 1.0.1, chapter 13.4.7).
        /// </summary>
        /// <param name="Reason">An optional reason.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task CloseAsync(ConnectionCloseReasons?  Reason              = null,
                                     CancellationToken        CancellationToken   = default)
        {

            await processingLock.WaitAsync(CancellationToken);

            try
            {

                StopTimer();

                if (IsClosed)
                    return;

                await SendAsync(
                          new SHIPCloseMessage(
                              new ConnectionClose(
                                  ConnectionClosePhases.Announce,
                                  (UInt32) Timeouts.CloseConfirm.TotalMilliseconds,
                                  Reason
                              )
                          ),
                          CancellationToken
                      );

                await CloseTransportAsync(Reason?.AsText(), null, CancellationToken);

            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion

        #region (internal) RetireAsync(CancellationToken = default)

        /// <summary>
        /// Close this connection, because there is another one to the same
        /// communication partner (SHIP TS 1.0.1, chapter 12.2.2).
        ///
        /// Within the data exchange this is announced, with the reason
        /// "unspecific": "removedConnection" would tell the partner that it is no
        /// longer known here. Before that there is nothing to terminate, and the
        /// network connection is just closed. ship-go does the same.
        /// </summary>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        internal async Task RetireAsync(CancellationToken CancellationToken = default)
        {

            if (State == SHIPMessageExchangeStates.SmeStateComplete)
            {
                await CloseAsync(ConnectionCloseReasons.Unspecific, CancellationToken);
                return;
            }

            await processingLock.WaitAsync(CancellationToken);

            try
            {

                StopTimer();

                if (!IsClosed)
                    await CloseTransportAsync("double connection", CancellationToken);

            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion

        #region TransportClosedAsync(Reason = null, CancellationToken = default)

        /// <summary>
        /// The transport below this connection is gone: the communication partner
        /// hung up, or the network did it for both.
        ///
        /// SHIP itself has no message for this - nobody is left to send one - so
        /// the network layer has to say it. Without that a node would keep the
        /// connection for as long as it runs, and refuse the partner which comes
        /// back as a double connection.
        /// </summary>
        /// <param name="Reason">What the network layer knows about it.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        public async Task TransportClosedAsync(String?            Reason              = null,
                                               CancellationToken  CancellationToken   = default)
        {

            // The usual case: this connection closes the transport itself, and
            // reports it. It holds the lock while it does, and the network layer
            // may not return from closing before it has told us - so waiting for
            // the lock here would be waiting for each other.
            if (closingTransport || IsClosed)
                return;

            await processingLock.WaitAsync(CancellationToken);

            try
            {
                StopTimer();
                ReportClosed(Reason);
            }
            finally
            {
                processingLock.Release();
            }

        }

        #endregion


        #region (private) Hello phase, chapter 13.4.4.1

        private async Task StartHelloAsync(CancellationToken CancellationToken)
        {

            SetState(SHIPMessageExchangeStates.SmeHelloState);

            if (trustProvider.IsTrusted(RemoteSKI))
            {

                SetState(SHIPMessageExchangeStates.SmeHelloStateReadyInit);

                await SendHelloAsync(ConnectionHelloPhase.Ready, Timeouts.HelloInit, false, CancellationToken);

                SetState(SHIPMessageExchangeStates.SmeHelloStateReadyListen);
                StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.HelloInit);

            }

            else
            {

                SetState(SHIPMessageExchangeStates.SmeHelloStatePendingInit);

                await SendHelloAsync(ConnectionHelloPhase.Pending, Timeouts.HelloInit, false, CancellationToken);

                SetState(SHIPMessageExchangeStates.SmeHelloStatePendingListen);
                StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.HelloInit);

                // Nobody is going to accept this communication partner, so there is
                // no point in letting it wait.
                if (!trustProvider.AllowWaitingForTrust(RemoteSKI))
                    await AbortHelloAsync("The communication partner is not trusted!", CancellationToken);

            }

        }

        private async Task ProcessHelloAsync(ConnectionHello    Hello,
                                             CancellationToken  CancellationToken)
        {

            if (!Hello.Phase.IsDefined)
            {
                await AbortHelloAsync($"Unknown connection hello phase '{Hello.Phase}'!", CancellationToken);
                return;
            }

            #region "aborted": the communication partner gave up

            if (Hello.Phase == ConnectionHelloPhase.Aborted)
            {
                StopTimer();
                SetState(SHIPMessageExchangeStates.SmeHelloStateRemoteAbortDone);
                await CloseTransportAsync("The communication partner aborted the connection!", CancellationToken);
                return;
            }

            #endregion

            #region We announced "ready" and are waiting for the communication partner

            if (State == SHIPMessageExchangeStates.SmeHelloStateReadyListen)
            {

                // Both sides are ready.
                if (Hello.Phase == ConnectionHelloPhase.Ready)
                {

                    StopTimer();
                    SetState(SHIPMessageExchangeStates.SmeHelloStateOk);

                    await StartProtocolHandshakeAsync(CancellationToken);
                    return;

                }

                // The communication partner asks us to keep waiting.
                if (Hello.ProlongationRequest == true)
                {

                    if (trustProvider.AllowWaitingForTrust(RemoteSKI))
                        StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.HelloInit);

                    await SendHelloAsync(ConnectionHelloPhase.Ready, Timeouts.HelloInit, false, CancellationToken);
                    return;

                }

                // The communication partner is still waiting for a trust decision
                // of its user; there is nothing for us to do but to keep waiting.
                return;

            }

            #endregion

            #region We announced "pending" and are waiting for a trust decision

            // The communication partner is ready and announces how long it waits,
            // so that we can ask for a prolongation in time.
            if (Hello.Phase == ConnectionHelloPhase.Ready)
            {

                if (!Hello.Waiting.HasValue)
                {
                    await AbortHelloAsync("A connection hello of phase 'ready' has to announce its waiting time!", CancellationToken);
                    return;
                }

                remoteAnnouncedReady  = true;
                lastReceivedWaiting    = TimeSpan.FromMilliseconds(Hello.Waiting.Value);

                if (!TryScheduleProlongation(Hello.Waiting.Value, out var readyErrorResponse))
                    await AbortHelloAsync(readyErrorResponse, CancellationToken);

                return;

            }

            // The communication partner is waiting as well and announces its waiting time.
            if (Hello.Waiting.HasValue && !Hello.ProlongationRequest.HasValue)
            {

                lastReceivedWaiting = TimeSpan.FromMilliseconds(Hello.Waiting.Value);

                if (!TryScheduleProlongation(Hello.Waiting.Value, out var pendingErrorResponse))
                    await AbortHelloAsync(pendingErrorResponse, CancellationToken);

                return;

            }

            // The communication partner asks us to keep waiting.
            if (Hello.ProlongationRequest == true)
            {
                await SendHelloAsync(ConnectionHelloPhase.Pending, Timeouts.HelloInit, false, CancellationToken);
                return;
            }

            #endregion

            await AbortHelloAsync("Received an invalid connection hello!", CancellationToken);

        }

        private Boolean TryScheduleProlongation(UInt32 WaitingMilliseconds, out String ErrorResponse)
        {

            ErrorResponse = "";

            var waiting = TimeSpan.FromMilliseconds(WaitingMilliseconds);

            // A waiting time below the minimum is a protocol violation: it would
            // leave no room for the prolongation mechanism (chapter 13.4.4.1.3).
            if (waiting < Timeouts.HelloProlongMinimum)
            {
                ErrorResponse = $"The announced waiting time of {waiting.TotalMilliseconds} ms is below the minimum of {Timeouts.HelloProlongMinimum.TotalMilliseconds} ms!";
                return false;
            }

            StopTimer();

            // Ask for a prolongation before the timer of the communication partner expires.
            var prolongIn = waiting >= Timeouts.HelloProlongThresholdIncrement
                                ? waiting - Timeouts.HelloProlongThresholdIncrement
                                : Timeouts.HelloProlongThresholdIncrement;

            StartTimer(SHIPHandshakeTimers.SendProlongationRequest, prolongIn);

            return true;

        }

        private async Task HelloPendingTimeoutAsync(SHIPHandshakeTimers  ExpiredTimer,
                                                    CancellationToken    CancellationToken)
        {

            // Nobody is going to accept this communication partner any more.
            if (!trustProvider.AllowWaitingForTrust(RemoteSKI))
            {
                SetState(SHIPMessageExchangeStates.SmeHelloStatePendingTimeout);
                await AbortHelloAsync("No trust decision was made in time!", CancellationToken);
                return;
            }

            if (ExpiredTimer != SHIPHandshakeTimers.SendProlongationRequest)
            {
                SetState(SHIPMessageExchangeStates.SmeHelloStatePendingTimeout);
                await AbortHelloAsync("No trust decision was made in time!", CancellationToken);
                return;
            }

            await SendHelloAsync(ConnectionHelloPhase.Pending, TimeSpan.Zero, true, CancellationToken);

            StartTimer(
                SHIPHandshakeTimers.ProlongationRequestReply,
                lastReceivedWaiting > TimeSpan.Zero
                    ? lastReceivedWaiting
                    : Timeouts.HelloInit
            );

        }

        private Task SendHelloAsync(ConnectionHelloPhase  Phase,
                                    TimeSpan              Waiting,
                                    Boolean               ProlongationRequest,
                                    CancellationToken     CancellationToken)

            => SendAsync(
                   new SHIPHelloMessage(
                       new ConnectionHello(
                           Phase,
                           Waiting > TimeSpan.Zero ? (UInt32) Waiting.TotalMilliseconds : null,
                           ProlongationRequest     ? true                               : null
                       )
                   ),
                   CancellationToken
               );

        private async Task AbortHelloAsync(String             Reason,
                                           CancellationToken  CancellationToken)
        {

            StopTimer();
            SetState(SHIPMessageExchangeStates.SmeHelloStateAbort);

            await SendHelloAsync(ConnectionHelloPhase.Aborted, TimeSpan.Zero, false, CancellationToken);

            SetState(SHIPMessageExchangeStates.SmeHelloStateAbortDone);

            await CloseTransportAsync(Reason, CancellationToken);

        }

        #endregion

        #region (private) Protocol handshake, chapter 13.4.4.2

        private async Task StartProtocolHandshakeAsync(CancellationToken CancellationToken)
        {

            switch (Role)
            {

                case SHIPRoles.Server:
                    SetState(SHIPMessageExchangeStates.SmeProtHStateServerInit);
                    StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.CMI);
                    SetState(SHIPMessageExchangeStates.SmeProtHStateServerListenProposal);
                    break;

                case SHIPRoles.Client:
                    SetState(SHIPMessageExchangeStates.SmeProtHStateClientInit);
                    await SendProtocolHandshakeAsync(ProtocolHandshakeTypeTypes.announceMax, CancellationToken);
                    StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.CMI);
                    SetState(SHIPMessageExchangeStates.SmeProtHStateClientListenChoice);
                    break;

            }

        }

        private async Task ProcessProtocolHandshakeAsync(ASHIPMessage       Message,
                                                         CancellationToken  CancellationToken)
        {

            // The communication partner rejected our proposal.
            if (Message is SHIPHandshakeErrorMessage errorMessage)
            {
                await FailAsync($"The communication partner aborted the protocol handshake: {(MessageProtocolHandshakeErrors) errorMessage.MessageProtocolHandshakeError.Error}", CancellationToken);
                return;
            }

            if (Message is not SHIPHandshakeMessage handshakeMessage)
            {
                await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.UnexpectedMessage, CancellationToken);
                return;
            }

            var handshake = handshakeMessage.MessageProtocolHandshake;

            switch (State)
            {

                #region The server receives the proposal of the client and selects

                case SHIPMessageExchangeStates.SmeProtHStateServerListenProposal:
                    {

                        if (handshake.HandshakeType != ProtocolHandshakeTypeTypes.announceMax)
                        {
                            await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.UnexpectedMessage, CancellationToken);
                            return;
                        }

                        if (!IsSupported(handshake))
                        {
                            await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.SelectionMismatch, CancellationToken);
                            return;
                        }

                        StopTimer();

                        await SendProtocolHandshakeAsync(ProtocolHandshakeTypeTypes.select, CancellationToken);

                        StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.CMI);
                        SetState(SHIPMessageExchangeStates.SmeProtHStateServerListenConfirm);

                    }
                    return;

                #endregion

                #region The server receives the confirmation of its selection

                case SHIPMessageExchangeStates.SmeProtHStateServerListenConfirm:
                    {

                        if (handshake.HandshakeType != ProtocolHandshakeTypeTypes.select)
                        {
                            await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.SelectionMismatch, CancellationToken);
                            return;
                        }

                        StopTimer();
                        SetState(SHIPMessageExchangeStates.SmeProtHStateServerOk);

                        await StartPinVerificationAsync(CancellationToken);

                    }
                    return;

                #endregion

                #region The client receives the selection of the server and confirms

                case SHIPMessageExchangeStates.SmeProtHStateClientListenChoice:
                    {

                        if (handshake.HandshakeType != ProtocolHandshakeTypeTypes.select)
                        {
                            await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.UnexpectedMessage, CancellationToken);
                            return;
                        }

                        if (!IsSupported(handshake))
                        {
                            await AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors.SelectionMismatch, CancellationToken);
                            return;
                        }

                        StopTimer();

                        // Confirm the selection of the server by echoing it.
                        await SendProtocolHandshakeAsync(ProtocolHandshakeTypeTypes.select, CancellationToken);

                        SetState(SHIPMessageExchangeStates.SmeProtHStateClientOk);

                        await StartPinVerificationAsync(CancellationToken);

                    }
                    return;

                #endregion

            }

        }

        /// <summary>
        /// Whether the announced or selected protocol can be spoken by this implementation.
        /// </summary>
        private static Boolean IsSupported(MessageProtocolHandshake Handshake)

            => Handshake.Version.Major == Version.Major &&
               Handshake.Version.Minor == Version.Minor &&
               Handshake.Formats.Contains(MessageProtocolFormat.JSON_UTF8);

        private Task SendProtocolHandshakeAsync(ProtocolHandshakeTypeTypes  HandshakeType,
                                                CancellationToken           CancellationToken)

            => SendAsync(
                   new SHIPHandshakeMessage(
                       new MessageProtocolHandshake(
                           HandshakeType,
                           new MessageProtocolHandshakeVersion(Version.Major, Version.Minor),
                           // JSON-UTF16 is optional and not implemented here.
                           [ MessageProtocolFormat.JSON_UTF8 ]
                       )
                   ),
                   CancellationToken
               );

        private async Task AbortProtocolHandshakeAsync(MessageProtocolHandshakeErrors  Error,
                                                       CancellationToken               CancellationToken)
        {

            StopTimer();

            await SendAsync(
                      new SHIPHandshakeErrorMessage(
                          new MessageProtocolHandshakeError((Byte) Error)
                      ),
                      CancellationToken
                  );

            await FailAsync($"The protocol handshake failed: {Error}", CancellationToken);

        }

        #endregion

        #region (private) PIN verification, chapter 13.4.5

        private async Task StartPinVerificationAsync(CancellationToken CancellationToken)
        {

            SetState(SHIPMessageExchangeStates.SmePinStateCheckInit);

            // This implementation does not support PIN based authentication,
            // which is what all known implementations do.
            await SendAsync(
                      new SHIPPinStateMessage(
                          new ConnectionPinState(PinState.None)
                      ),
                      CancellationToken
                  );

            SetState(SHIPMessageExchangeStates.SmePinStateCheckListen);
            StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.CMI);

        }

        private async Task ProcessPinStateAsync(ConnectionPinState  PinState,
                                                CancellationToken   CancellationToken)
        {

            StopTimer();

            if (PinState.PinState != SHIP.PinState.None)
            {
                SetState(SHIPMessageExchangeStates.SmePinStateCheckError);
                await FailAsync($"The PIN state '{PinState.PinState}' is not supported!", CancellationToken);
                return;
            }

            SetState(SHIPMessageExchangeStates.SmePinStateCheckOk);

            await StartAccessMethodsAsync(CancellationToken);

        }

        #endregion

        #region (private) Access methods, chapter 13.4.6

        private async Task StartAccessMethodsAsync(CancellationToken CancellationToken)
        {

            accessMethodsAnswered  = false;
            accessMethodsReceived  = false;

            await SendAsync(new SHIPAccessMethodsRequestMessage(), CancellationToken);

            SetState(SHIPMessageExchangeStates.SmeAccessMethodsRequest);
            StartTimer(SHIPHandshakeTimers.WaitForReady, Timeouts.CMI);

        }

        private async Task ProcessAccessMethodsAsync(ASHIPMessage       Message,
                                                     CancellationToken  CancellationToken)
        {

            switch (Message)
            {

                case SHIPAccessMethodsRequestMessage:
                    await SendAsync(
                              new SHIPAccessMethodsMessage(
                                  new AccessMethodsType(LocalSHIPId, null, null)
                              ),
                              CancellationToken
                          );
                    accessMethodsAnswered = true;
                    break;

                case SHIPAccessMethodsMessage accessMethodsMessage:
                    RemoteSHIPId           = accessMethodsMessage.AccessMethods.Id;
                    accessMethodsReceived  = true;
                    break;

                // The communication partner is already talking to the
                // application while this side is still waiting for an answer to
                // its own access methods request. The implementation guideline
                // § 2.1 is explicit about it: incoming SPINE messages are passed
                // to the application immediately, even if an access methods
                // query is pending. Whatever the application answers is queued
                // until the connection is complete.
                case SHIPDataMessage dataMessage:
                    if (dataMessage.Data.Payload is JObject earlyDatagram)
                        OnSPINEDataReceived?.Invoke(this, earlyDatagram);
                    return;

                default:
                    await FailAsync("Expected an access methods request or response!", CancellationToken);
                    return;

            }

            // Only the first exchange completes the handshake. Later questions
            // are answered without walking through the state machine again -
            // announcing a connection as completed twice would have every
            // application above start twice.
            if (State == SHIPMessageExchangeStates.SmeAccessMethodsRequest &&
                accessMethodsAnswered &&
                accessMethodsReceived)
            {

                StopTimer();

                SetState(SHIPMessageExchangeStates.SmeStateApproved);

                // Whatever the application answered while the access methods
                // were still being exchanged goes out now, in the order it was
                // written. The connection is complete once nothing is left:
                // until then further answers have to queue behind these.
                while (true)
                {

                    JObject? datagram;

                    lock (pendingDataLock)
                    {
                        if (!pendingData.TryDequeue(out datagram))
                        {
                            State = SHIPMessageExchangeStates.SmeStateComplete;
                            break;
                        }
                    }

                    await SendAsync(
                              new SHIPDataMessage(
                                  new DataType(
                                      new HeaderType(Version.ProtocolId),
                                      datagram
                                  )
                              ),
                              CancellationToken
                          );

                }

                OnStateChanged?.Invoke(this, State);

                OnCompleted?.Invoke(this);

            }

        }

        #endregion

        #region (private) Connection close, chapter 13.4.7

        private async Task ProcessCloseAsync(SHIPCloseMessage   CloseMessage,
                                             CancellationToken  CancellationToken)
        {

            StopTimer();

            if (CloseMessage.ConnectionClose.Phase == ConnectionClosePhases.Announce)
                await SendAsync(
                          new SHIPCloseMessage(
                              new ConnectionClose(ConnectionClosePhases.Confirm)
                          ),
                          CancellationToken
                      );

            await CloseTransportAsync(null, CancellationToken);

        }

        #endregion


        #region (private) Helpers

        private async Task SendAsync(ASHIPMessage       Message,
                                     CancellationToken  CancellationToken)
        {
            if (!transport.IsClosed)
                await transport.SendAsync(Message.ToByteArray(), CancellationToken);
        }

        /// <summary>
        /// Refuse a message which arrived during the connection mode
        /// initialisation.
        ///
        /// A server answers before it closes, and the order is the point: the
        /// CMI phase exists so that both sides can agree on a format *before*
        /// anything else is exchanged, and a server which just drops the
        /// connection leaves the client unable to tell an incompatible partner
        /// from a broken network. It therefore sends its own CMI message -
        /// "message type 0, CmiHead 0 is all I speak" - and closes afterwards
        /// (chapter 13.4.3, CMI_STATE_SERVER_EVALUATE).
        ///
        /// A client says nothing: it has already sent its own initialisation
        /// and has been answered with something it cannot use, so there is
        /// nothing left to agree on.
        /// </summary>
        /// <param name="ErrorResponse">What was wrong.</param>
        /// <param name="CancellationToken">An optional cancellation token.</param>
        private async Task RefuseCmiAsync(String             ErrorResponse,
                                          CancellationToken  CancellationToken)
        {

            if (Role == SHIPRoles.Server &&
                State is SHIPMessageExchangeStates.CmiStateServerWait
                      or SHIPMessageExchangeStates.CmiStateServerEvaluate)
            {

                SetState(SHIPMessageExchangeStates.CmiStateServerEvaluate);

                await SendAsync(new SHIPInitMessage(), CancellationToken);

            }

            await FailAsync(ErrorResponse, CancellationToken);

        }

        private async Task FailAsync(String             ErrorResponse,
                                     CancellationToken  CancellationToken)
        {

            Error = ErrorResponse;

            StopTimer();
            SetState(SHIPMessageExchangeStates.SmeStateError);

            await CloseTransportAsync(ErrorResponse, CancellationToken);

        }

        private Task CloseTransportAsync(String?            Reason,
                                         CancellationToken  CancellationToken)

            => CloseTransportAsync(Reason, Reason, CancellationToken);

        private async Task CloseTransportAsync(String?            Reason,
                                               String?            ReportedReason,
                                               CancellationToken  CancellationToken)
        {

            closingTransport = true;

            try
            {
                if (!transport.IsClosed)
                    await transport.CloseAsync(Reason, CancellationToken);
            }
            finally
            {
                ReportClosed(ReportedReason);
            }

        }

        private void ReportClosed(String? Reason)
        {
            if (Interlocked.Exchange(ref closed, 1) == 0)
                OnClosed?.Invoke(this, Reason);
        }

        private void SetState(SHIPMessageExchangeStates NewState)
        {

            State = NewState;

            OnStateChanged?.Invoke(this, NewState);

        }

        private void StartTimer(SHIPHandshakeTimers  Timer,
                                TimeSpan             Timeout)
        {

            StopTimer();

            runningTimer = Timer;

            timer = timeProvider.CreateTimer(
                        _ => _ = TimeoutAsync(),
                        null,
                        Timeout,
                        System.Threading.Timeout.InfiniteTimeSpan
                    );

        }

        private void StopTimer()
        {

            timer?.Dispose();
            timer         = null;
            runningTimer  = SHIPHandshakeTimers.None;

        }

        #endregion

    }

}
