import Foundation
import MirageKit
import WinSDK

struct Request: Decodable, Sendable {
    let id: Int
    let op: String
    let device: Foundation.UUID?
    let text, key, path, volume: String?
    let x, y: Int?
    let down, shell, bluetooth: Bool?
    var value: String { text ?? "" }
}

// 管道仅传控制消息，像素由 QEMU 的共享映射提供。
final class Pipe: @unchecked Sendable {
    private let inputHandle, outputHandle: HANDLE
    private let output = DispatchQueue(label: "MirageHost.output")
    init(_ name: String) throws {
        guard Foundation.UUID(uuidString: name) != nil else { throw MirageError.invalid("无效的管道标识") }
        let path = "\\\\.\\pipe\\Mirage-" + name
        inputHandle = try Self.open(path + "-cmd", GENERIC_READ)
        outputHandle = try Self.open(path + "-event", DWORD(GENERIC_WRITE))
    }

    private static func open(_ path: String, _ access: DWORD) throws -> HANDLE {
        let h = path.withCString(encodedAs: UTF16.self) {
            CreateFileW($0, access, 0, nil, DWORD(OPEN_EXISTING), 0, nil)
        }
        guard let h, h != INVALID_HANDLE_VALUE else { throw MirageError.io("无法连接 Mirage 前端") }
        return h
    }

    func send(_ object: [String: Any]) {
        guard var data = try? JSONSerialization.data(withJSONObject: object) else { return }
        data.append(10)
        let message = data
        output.async { [self] in
            message.withUnsafeBytes { (buf: UnsafeRawBufferPointer) in
                var offset = 0
                while offset < buf.count {
                    var written: DWORD = 0
                    guard WriteFile(outputHandle, buf.baseAddress! + offset, DWORD(buf.count - offset), &written, nil),
                          written > 0 else { return }
                    offset += Int(written)
                }
            }
        }
    }

    func requests() -> AsyncStream<Request> {
        AsyncStream { stream in
            Thread.detachNewThread { [self] in
                defer { stream.finish() }
                var buffer = [UInt8](repeating: 0, count: 16384)
                var pending = Data()
                let decoder = JSONDecoder()
                while true {
                    var count: DWORD = 0
                    guard ReadFile(inputHandle, &buffer, 16384, &count, nil), count > 0 else { break }
                    pending.append(contentsOf: buffer.prefix(Int(count)))
                    if pending.count > 1048576 { break }
                    while let end = pending.firstIndex(of: 10) {
                        let line = pending[..<end]
                        pending.removeSubrange(...end)
                        if let request = try? decoder.decode(Request.self, from: line) {
                            stream.yield(request)
                        } else {
                            send(["id": 0, "error": "无法解析控制消息"])
                        }
                    }
                }
            }
        }
    }
}

@main
struct Bridge {
    @MainActor static func main() async throws {
        guard CommandLine.arguments.count == 2 else { return }
        let pipe = try Pipe(CommandLine.arguments[1])
        let host = try DeviceHost(pipe: pipe)
        for await request in pipe.requests() {
            if request.op == "touch" {
                host.touch(request)
            } else {
                Task { await host.request(request) }
            }
        }
        // 前端断开连接时让正在提交的镜像操作结束，保留独立运行的设备。
        while host.busy { try await Task.sleep(nanoseconds: 50_000_000) }
    }
}
