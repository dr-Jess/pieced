//
//  WireMessages.swift
//  app
//
//  Protocol v2 messages (tools/stream/README.md). MotionSample (MotionLogger.swift)
//  encodes one sample inside a MotionBatch.
//

import Foundation

nonisolated struct Hello: Encodable, Sendable {
    var type = "hello"
    var v = StreamClient.protocolVersion
    let sid: Int
    var role = "phone"
    let name: String
}

/// The newest sample and the ones before it, newest first, so one lost packet loses nothing.
nonisolated struct MotionBatch: Encodable, Sendable {
    var type = "motion"
    var v = StreamClient.protocolVersion
    let sid: Int
    let samples: [MotionSample]
}

nonisolated struct Bye: Encodable, Sendable {
    var type = "bye"
    var v = StreamClient.protocolVersion
    let sid: Int
}

/// Sent by the game about once a second.
nonisolated struct Ack: Decodable, Sendable, Equatable {
    let type: String
    let sid: Int
    let last: Int
    let rx: Int
    let dropped: Int
    let recovered: Int
}
