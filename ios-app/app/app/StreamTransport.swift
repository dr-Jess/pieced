//
//  StreamTransport.swift
//  app
//
//  Moves whole messages between the app and the game, over UDP or TCP. The protocol
//  (hello, batching, acks) lives in StreamClient; transports only frame and move bytes.
//  Protocol: tools/stream/README.md
//

import Foundation
import Network

enum TransportKind: String, CaseIterable, Identifiable, Sendable {
    case udp, tcp
    var id: String { rawValue }
    var label: String { rawValue.uppercased() }
}

/// Every method and callback runs on the queue passed to `start`.
nonisolated protocol StreamTransport: AnyObject {
    /// Ready to send. For UDP this says nothing about whether the game is there; only acks do.
    var onReady: (() -> Void)? { get set }
    /// One whole message from the game.
    var onReceive: ((Data) -> Void)? { get set }
    /// The transport can't continue (e.g. TCP connection refused or lost).
    var onFailure: ((String) -> Void)? { get set }

    func start(queue: DispatchQueue)
    func send(_ message: Data)
    /// Sends `finalMessage` (if any), then closes.
    func close(after finalMessage: Data?)
}

func makeTransport(_ kind: TransportKind, host: String, port: NWEndpoint.Port) -> StreamTransport {
    switch kind {
    case .udp: UdpTransport(host: host, port: port)
    case .tcp: TcpTransport(host: host, port: port)
    }
}

// MARK: - UDP

/// One message per datagram.
nonisolated final class UdpTransport: StreamTransport, @unchecked Sendable { // used only on its queue
    static let maxDatagram = 1200

    var onReady: (() -> Void)?
    var onReceive: ((Data) -> Void)?
    var onFailure: ((String) -> Void)?

    private let connection: NWConnection
    private var queue: DispatchQueue?

    init(host: String, port: NWEndpoint.Port) {
        connection = NWConnection(host: NWEndpoint.Host(host), port: port, using: .udp)
    }

    func start(queue: DispatchQueue) {
        self.queue = queue
        connection.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.onReady?()
                self.receive()
            case .failed(let error):
                self.onFailure?(error.localizedDescription)
            default:
                break
            }
        }
        connection.start(queue: queue)
    }

    func send(_ message: Data) {
        guard message.count <= Self.maxDatagram else {
            assertionFailure("\(message.count)-byte message exceeds the datagram limit")
            return
        }
        connection.send(content: message, completion: .contentProcessed { _ in })
    }

    func close(after finalMessage: Data?) {
        connection.stateUpdateHandler = nil
        guard let finalMessage, connection.state == .ready else {
            connection.cancel()
            return
        }
        connection.send(content: finalMessage, completion: .contentProcessed { [connection] _ in connection.cancel() })
    }

    private func receive() {
        connection.receiveMessage { [weak self] data, _, _, error in
            guard let self else { return }
            if let data, !data.isEmpty { self.onReceive?(data) }
            switch self.connection.state {
            case .cancelled, .failed: return
            default: break
            }
            if error != nil {
                // Typically ICMP "port unreachable": the game isn't listening yet. Keep sending; just don't spin.
                self.queue?.asyncAfter(deadline: .now() + 0.25) { [weak self] in self?.receive() }
            } else {
                self.receive()
            }
        }
    }
}

// MARK: - TCP

/// Newline-delimited messages over one connection.
nonisolated final class TcpTransport: StreamTransport, @unchecked Sendable { // used only on its queue
    var onReady: (() -> Void)?
    var onReceive: ((Data) -> Void)?
    var onFailure: ((String) -> Void)?

    private let connection: NWConnection
    private var buffer = Data()

    init(host: String, port: NWEndpoint.Port) {
        let tcp = NWProtocolTCP.Options()
        tcp.noDelay = true          // send each message immediately instead of batching (Nagle)
        tcp.connectionTimeout = 5
        connection = NWConnection(host: NWEndpoint.Host(host), port: port, using: NWParameters(tls: nil, tcp: tcp))
    }

    func start(queue: DispatchQueue) {
        connection.stateUpdateHandler = { [weak self] state in
            guard let self else { return }
            switch state {
            case .ready:
                self.onReady?()
                self.receive()
            case .waiting(let error):
                // e.g. connection refused: the game isn't running or the IP is wrong.
                self.onFailure?(error.localizedDescription)
            case .failed(let error):
                self.onFailure?(error.localizedDescription)
            default:
                break
            }
        }
        connection.start(queue: queue)
    }

    func send(_ message: Data) {
        var line = message
        line.append(0x0A)
        connection.send(content: line, completion: .contentProcessed { _ in })
    }

    func close(after finalMessage: Data?) {
        connection.stateUpdateHandler = nil
        guard var line = finalMessage, connection.state == .ready else {
            connection.cancel()
            return
        }
        line.append(0x0A)
        connection.send(content: line, completion: .contentProcessed { [connection] _ in connection.cancel() })
    }

    private func receive() {
        connection.receive(minimumIncompleteLength: 1, maximumLength: 4096) { [weak self] data, _, isComplete, error in
            guard let self else { return }
            if let data { self.buffer.append(data) }
            while let newline = self.buffer.firstIndex(of: 0x0A) {
                let line = self.buffer[self.buffer.startIndex..<newline]
                self.buffer.removeSubrange(self.buffer.startIndex...newline)
                if !line.isEmpty { self.onReceive?(Data(line)) }
            }
            if isComplete || error != nil {
                self.onFailure?("Game closed the connection")
            } else {
                self.receive()
            }
        }
    }
}
