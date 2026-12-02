//
//  StreamClient.swift
//  app
//
//  Streams motion to the game with protocol v2 over a StreamTransport (UDP or TCP):
//  a session id, a hello every second, the last 3 samples in every motion message,
//  and connection state driven by the game's acks. Protocol: tools/stream/README.md
//

import Foundation
import Network

/// All work happens on a private serial queue, so `send` is safe to call from the CoreMotion queue.
nonisolated final class StreamClient: @unchecked Sendable {
    enum State: Equatable, Sendable {
        case disconnected
        /// Sending, but no ack from the game yet.
        case connecting
        /// The game acked within the last few seconds.
        case connected
        /// No ack for a while; still sending in case the game comes back.
        case noResponse
        case failed(String)
    }

    static let protocolVersion = 2
    static let samplesPerMessage = 3
    static let helloInterval: TimeInterval = 1
    static let ackTimeout: TimeInterval = 3

    /// Called on the main actor whenever the connection state changes.
    var onStateChange: (@MainActor @Sendable (State) -> Void)?
    /// Called on the main actor with each ack: the game's view of this stream.
    var onAck: (@MainActor @Sendable (Ack) -> Void)?

    private let queue = DispatchQueue(label: "pieced.stream-client")
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()
    private var transport: StreamTransport?
    private var transportKind = TransportKind.udp
    private var deviceName = ""
    private var sid = 0
    private var recent: [MotionSample] = []   // newest first
    private var heartbeat: DispatchSourceTimer?
    private var isReady = false
    private var startedAt = DispatchTime.now()
    private var lastAck: DispatchTime?
    private var state = State.disconnected

    func connect(host: String, port: UInt16, deviceName: String, transport kind: TransportKind) {
        queue.async { [self] in
            teardown(sendBye: true)
            guard let nwPort = NWEndpoint.Port(rawValue: port), !host.isEmpty else {
                publish(.failed("Invalid host or port"))
                return
            }
            self.deviceName = deviceName
            transportKind = kind
            sid = Int.random(in: 1...Int(Int32.max))
            recent = []
            lastAck = nil
            startedAt = .now()

            let transport = makeTransport(kind, host: host, port: nwPort)
            self.transport = transport
            transport.onReady = { [weak self, weak transport] in
                guard let self, let transport, transport === self.transport else { return }
                self.isReady = true
                self.sendHello()
            }
            transport.onReceive = { [weak self, weak transport] data in
                guard let self, let transport, transport === self.transport else { return }
                self.handle(data)
            }
            transport.onFailure = { [weak self, weak transport] reason in
                guard let self, let transport, transport === self.transport else { return }
                self.teardown(sendBye: false)
                self.publish(.failed(reason))
            }
            publish(.connecting)
            transport.start(queue: queue)
            startHeartbeat()
        }
    }

    func disconnect() {
        queue.async { [self] in
            teardown(sendBye: true)
            publish(.disconnected)
        }
    }

    /// Drops the sample if not connected.
    func send(_ sample: MotionSample) {
        queue.async { [self] in
            guard isReady, let transport else { return }
            recent.insert(sample, at: 0)
            if recent.count > Self.samplesPerMessage { recent.removeLast(recent.count - Self.samplesPerMessage) }
            // Over UDP, drop the oldest repeats rather than ever send an oversized datagram.
            var samples = recent
            while !samples.isEmpty, let data = try? encoder.encode(MotionBatch(sid: sid, samples: samples)) {
                if transportKind == .tcp || data.count <= UdpTransport.maxDatagram {
                    transport.send(data)
                    return
                }
                samples.removeLast()
            }
        }
    }

    // MARK: - Private (queue only)

    private func sendHello() {
        guard isReady, let transport, let data = try? encoder.encode(Hello(sid: sid, name: deviceName)) else { return }
        transport.send(data)
    }

    private func handle(_ data: Data) {
        guard let ack = try? decoder.decode(Ack.self, from: data), ack.type == "ack", ack.sid == sid else { return }
        lastAck = .now()
        publish(.connected)
        if let onAck {
            Task { @MainActor in onAck(ack) }
        }
    }

    /// Every second: say hello (registers us, keeps the game from timing us out) and check for acks.
    private func startHeartbeat() {
        let timer = DispatchSource.makeTimerSource(queue: queue)
        timer.schedule(deadline: .now() + Self.helloInterval, repeating: Self.helloInterval)
        timer.setEventHandler { [weak self] in
            guard let self else { return }
            self.sendHello()
            let since = Double((DispatchTime.now().uptimeNanoseconds - (self.lastAck ?? self.startedAt).uptimeNanoseconds)) / 1e9
            if since > Self.ackTimeout { self.publish(.noResponse) }
        }
        heartbeat = timer
        timer.resume()
    }

    private func teardown(sendBye: Bool) {
        heartbeat?.cancel()
        heartbeat = nil
        let bye = sendBye && isReady ? try? encoder.encode(Bye(sid: sid)) : nil
        transport?.close(after: bye)
        transport = nil
        isReady = false
    }

    private func publish(_ newState: State) {
        guard newState != state else { return }
        state = newState
        guard let onStateChange else { return }
        Task { @MainActor in onStateChange(newState) }
    }
}
