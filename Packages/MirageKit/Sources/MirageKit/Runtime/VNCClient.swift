import Foundation

/// A small RFB 3.8 client for QEMU's VNC server on a unix socket: raw
/// frames in BGRA, desktop resizes, absolute pointer and key events. The
/// emulator's panel is QEMU's graphic console, so this is how its screen
/// shows up inside Mirage.
public final class VNCClient: @unchecked Sendable {
    public struct Frame: @unchecked Sendable {
        public let width: Int
        public let height: Int
        /// 内存顺序为 B、G、R、X。Windows 上 X 固定为 255，供 WinUI 直接读取。
        public let pixels: Data
        public let sequence: Int
        public internal(set) var streamID: UUID? = nil
        /// 相对同一连接上一帧的变更字节，按整行对齐。跨帧或尺寸变化时须复制整帧。
        public internal(set) var changedBytes: Range<Int>? = nil
        #if os(Windows)
        public internal(set) var isBlack = true
        #endif
    }

    private let socket: StreamSocket
    private let lock = NSLock()
    private var current = Frame(width: 0, height: 0, pixels: Data(), sequence: 0)
    private var scratch = Data()
    #if os(Windows)
    private var spare = Data()
    #endif
    private var frameHandler: (@Sendable (Frame) -> Void)?
    private var closeHandler: (@Sendable (Error?) -> Void)?
    private var buttons: UInt8 = 0
    private var lastPointer: (Int, Int) = (0, 0)
    public private(set) var name = ""

    private init(socket: StreamSocket) {
        self.socket = socket
    }

    public var size: (width: Int, height: Int) {
        lock.lock()
        defer { lock.unlock() }
        return (current.width, current.height)
    }

    public static func connect(path: String, timeout: TimeInterval = 15) async throws -> VNCClient {
        try await connect(.unix(path), timeout: timeout)
    }

    public static func connect(_ endpoint: QEMUEndpoint, timeout: TimeInterval = 15,
                               onFrame: (@Sendable (Frame) -> Void)? = nil) async throws -> VNCClient {
        let s = try await StreamSocket.connect(endpoint, timeout: timeout)
        let c = VNCClient(socket: s)
        if let onFrame { c.onFrame(onFrame) }
        try await runBlocking { try c.handshake() }
        return c
    }

    public func onFrame(_ handler: @escaping @Sendable (Frame) -> Void) {
        lock.lock()
        frameHandler = handler
        lock.unlock()
    }

    public func onClose(_ handler: @escaping @Sendable (Error?) -> Void) {
        lock.lock()
        closeHandler = handler
        lock.unlock()
    }

    private func handshake() throws {
        #if os(Windows)
        // TCP 已连接但服务端没有完成握手时，交回启动流程重试。
        socket.setReadTimeout(3)
        #endif
        let version = try socket.readExactly(12)
        guard version.starts(with: Data("RFB 003.".utf8)) else {
            throw MirageError.protocolError("Not a VNC server")
        }
        try socket.write(Data("RFB 003.008\n".utf8))
        let n = Int(try socket.readExactly(1)[0])
        if n == 0 {
            let len = Int(try socket.readExactly(4).beU32(0))
            let reason = String(decoding: try socket.readExactly(len), as: UTF8.self)
            throw MirageError.protocolError("VNC refused: \(reason)")
        }
        let types = try socket.readExactly(n)
        guard types.contains(1) else { throw MirageError.protocolError("VNC server wants authentication") }
        try socket.write(Data([1]))
        guard try socket.readExactly(4).beU32(0) == 0 else { throw MirageError.protocolError("VNC security handshake failed") }
        try socket.write(Data([1]))  // shared
        let initMsg = try socket.readExactly(24)
        let w = Int(initMsg.beU16(0)), h = Int(initMsg.beU16(2))
        let nameLen = Int(initMsg.beU32(20))
        name = String(decoding: try socket.readExactly(nameLen), as: UTF8.self)
        current = Frame(width: w, height: h, pixels: Self.blank(w, h), sequence: 0, streamID: UUID())

        // 32 bpp, depth 24, little endian, true colour, R<<16 G<<8 B
        var pf = Data([0, 0, 0, 0, 32, 24, 0, 1])
        pf.append(be16(255)); pf.append(be16(255)); pf.append(be16(255))
        pf.append(contentsOf: [16, 8, 0, 0, 0, 0])
        try socket.write(pf)
        let encodings: [Int32] = [0, -223, -257]  // Raw, DesktopSize, PointerTypeChange
        var enc = Data([2, 0])
        enc.append(be16(UInt16(encodings.count)))
        for e in encodings { enc.append(be32(UInt32(bitPattern: e))) }
        try socket.write(enc)
        try requestUpdate(incremental: false)
        #if os(Windows)
        // 熄屏期间可能长期没有增量帧。
        socket.setReadTimeout(0)
        #endif
        let t = Thread { [weak self] in self?.readLoop() }
        t.name = "VNC reader"
        t.start()
    }

    private static func blank(_ width: Int, _ height: Int) -> Data {
        var pixels = Data(count: width * height * 4)
        #if os(Windows)
        pixels.withUnsafeMutableBytes { makeOpaque($0) }
        #endif
        return pixels
    }

    #if os(Windows)
    private static func makeOpaque(_ bytes: UnsafeMutableRawBufferPointer) {
        var i = 0
        let mask = SIMD4<UInt32>(repeating: 0xFF00_0000)
        while i + 16 <= bytes.count {
            let group = bytes.loadUnaligned(fromByteOffset: i, as: SIMD4<UInt32>.self)
            bytes.storeBytes(of: group | mask, toByteOffset: i, as: SIMD4<UInt32>.self)
            i += 16
        }
        i += 3
        while i < bytes.count {
            bytes[i] = 255
            i += 4
        }
    }

    // 备用缓冲区保留上上帧，只需补齐上一帧的改动。仍被截图等持有时由 Data 写时复制。
    private func prepareBuffer(_ previous: Frame, full: Bool, pixels: inout Data) {
        guard spare.count == previous.pixels.count else {
            if full { pixels = Data(count: previous.pixels.count) }
            return
        }
        swap(&pixels, &spare)
        spare = Data()
        guard !full else { return }
        let range = previous.changedBytes ?? 0..<previous.pixels.count
        previous.pixels.withUnsafeBytes { (source: UnsafeRawBufferPointer) in
            pixels.withUnsafeMutableBytes { (target: UnsafeMutableRawBufferPointer) in
                _ = memcpy(target.baseAddress! + range.lowerBound, source.baseAddress! + range.lowerBound, range.count)
            }
        }
    }
    #endif

    private func receivePixels(_ buffer: UnsafeMutableRawBufferPointer) throws {
        try socket.readExactly(into: buffer)
        #if os(Windows)
        Self.makeOpaque(buffer)
        #endif
    }

    private func readRaw(x: Int, y: Int, w: Int, h: Int, width: Int, height: Int,
                         into pixels: inout Data) throws {
        guard x + w <= width, y + h <= height else {
            throw MirageError.protocolError("VNC rectangle exceeds framebuffer")
        }
        let count = w * h * 4
        if w == width {
            // 整帧无需复制上一帧。整行更新直接接收到目标区域。
            #if !os(Windows)
            if h == height { pixels = Data(count: count) }
            #endif
            let start = y * width * 4
            try pixels.withUnsafeMutableBytes { (dst: UnsafeMutableRawBufferPointer) in
                try receivePixels(UnsafeMutableRawBufferPointer(rebasing: dst[start..<(start + count)]))
            }
        } else {
            // 窄矩形在网络上连续，复用接收区，避免逐行调用 recv。
            if scratch.count < count { scratch.count = count }
            try scratch.withUnsafeMutableBytes { (buf: UnsafeMutableRawBufferPointer) in
                let src = UnsafeMutableRawBufferPointer(rebasing: buf[..<count])
                try receivePixels(src)
                pixels.withUnsafeMutableBytes { (dst: UnsafeMutableRawBufferPointer) in
                    for row in 0..<h {
                        memcpy(dst.baseAddress! + ((y + row) * width + x) * 4,
                               src.baseAddress! + row * w * 4, w * 4)
                    }
                }
            }
        }
    }

    private func requestUpdate(incremental: Bool) throws {
        let (w, h) = size
        var m = Data([3, incremental ? 1 : 0])
        m.append(be16(0)); m.append(be16(0))
        m.append(be16(UInt16(w))); m.append(be16(UInt16(h)))
        try socket.write(m)
    }

    private func readLoop() {
        var failure: Error?
        do {
            while true {
                let type = try socket.readExactly(1)[0]
                switch type {
                case 0:
                    try readFramebufferUpdate()
                case 1:
                    let hdr = try socket.readExactly(5)
                    _ = try socket.readExactly(Int(hdr.beU16(3)) * 6)
                case 2:
                    break
                case 3:
                    let hdr = try socket.readExactly(7)
                    _ = try socket.readExactly(Int(hdr.beU32(3)))
                default:
                    throw MirageError.protocolError("Unknown VNC message \(type)")
                }
            }
        } catch {
            failure = error
        }
        lock.lock()
        let h = closeHandler
        lock.unlock()
        h?(failure)
    }

    private func readFramebufferUpdate() throws {
        let hdr = try socket.readExactly(3)
        let count = Int(hdr.beU16(1))
        let previous = snapshot()
        var width = previous.width, height = previous.height
        var pixels = previous.pixels
        var changed = false
        var resized = false
        var firstRow = height, endRow = 0
        // 一个更新包可包含多个矩形，尺寸变更会舍弃此前所有区域。
        for _ in 0..<count {
            let r = try socket.readExactly(12)
            let x = Int(r.beU16(0)), y = Int(r.beU16(2)), w = Int(r.beU16(4)), h = Int(r.beU16(6))
            let encoding = Int32(bitPattern: r.beU32(8))
            switch encoding {
            case 0:
                guard w > 0, h > 0 else { continue }
                #if os(Windows)
                if !changed && !resized {
                    prepareBuffer(previous, full: w == width && h == height, pixels: &pixels)
                }
                #endif
                try readRaw(x: x, y: y, w: w, h: h, width: width, height: height, into: &pixels)
                firstRow = min(firstRow, y)
                endRow = max(endRow, y + h)
                changed = true
            case -223:
                width = w
                height = h
                pixels = Self.blank(w, h)
                changed = false
                resized = true
            case -257:
                // Pointer type change (absolute vs relative); the client
                // only sends absolute coordinates, so no update is needed.
                break
            default:
                throw MirageError.protocolError("Unexpected VNC encoding \(encoding)")
            }
        }
        // 发布完整快照，丢帧后的消费者可直接从新快照恢复。
        if changed || resized {
            #if os(Windows)
            spare = resized ? Data() : previous.pixels
            #endif
            let range = resized ? nil : (firstRow * width * 4)..<(endRow * width * 4)
            var frame = Frame(width: width, height: height, pixels: pixels,
                              sequence: previous.sequence + 1, streamID: previous.streamID, changedBytes: range)
            #if os(Windows)
            // 全黑帧之后只检查发生改动的行，避免在 WinUI 线程扫描像素。
            let scan = previous.isBlack ? (range ?? 0..<pixels.count) : 0..<pixels.count
            frame.isBlack = pixels.withUnsafeBytes { (bytes: UnsafeRawBufferPointer) in
                guard scan.count >= 4, let base = bytes.baseAddress else { return true }
                let start = base + scan.lowerBound
                return start.loadUnaligned(as: UInt32.self) == 0xFF00_0000
                    && memcmp(start, start + 4, scan.count - 4) == 0
            }
            #endif
            lock.lock()
            current = frame
            let handler = frameHandler
            lock.unlock()
            if changed { handler?(frame) }
        }
        try requestUpdate(incremental: !resized)
    }

    /// The current screen.
    public func snapshot() -> Frame {
        lock.lock()
        defer { lock.unlock() }
        return current
    }

    // MARK: Input

    /// Pointer at panel pixel (x, y); `pressed` is the finger.
    public func pointer(x: Int, y: Int, pressed: Bool) {
        let (w, h) = size
        let px = max(0, min(w - 1, x)), py = max(0, min(h - 1, y))
        lock.lock()
        buttons = pressed ? 1 : 0
        lastPointer = (px, py)
        lock.unlock()
        var m = Data([5, pressed ? 1 : 0])
        m.append(be16(UInt16(px)))
        m.append(be16(UInt16(py)))
        try? socket.write(m)
    }

    /// X11 keysym press / release.
    public func key(_ keysym: UInt32, down: Bool) {
        var m = Data([4, down ? 1 : 0, 0, 0])
        m.append(be32(keysym))
        try? socket.write(m)
    }

    public func close() {
        socket.close()
    }
}

private func be16(_ v: UInt16) -> Data { withUnsafeBytes(of: v.bigEndian) { Data($0) } }
private func be32(_ v: UInt32) -> Data { withUnsafeBytes(of: v.bigEndian) { Data($0) } }

extension Data {
    func beU16(_ off: Int) -> UInt16 {
        withUnsafeBytes { $0.loadUnaligned(fromByteOffset: off, as: UInt16.self).bigEndian }
    }

    func beU32(_ off: Int) -> UInt32 {
        withUnsafeBytes { $0.loadUnaligned(fromByteOffset: off, as: UInt32.self).bigEndian }
    }
}
