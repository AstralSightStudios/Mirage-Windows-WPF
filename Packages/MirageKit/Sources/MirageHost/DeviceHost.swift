import Foundation
import MirageKit

typealias Object = [String: Any]

@MainActor
final class DeviceHost {
    let pipe: Pipe
    let library: MirageLibrary
    var sessions: [UUID: DeviceSession] = [:]
    private(set) var busy = false
    private var refreshingArchive = false

    init(pipe: Pipe) throws {
        self.pipe = pipe
        library = try MirageLibrary.shared()
    }

    func touch(_ request: Request) {
        guard let id = request.device, let x = request.x, let y = request.y,
              let down = request.down else { return }
        sessions[id]?.touch(x: x, y: y, down: down)
    }

    func request(_ r: Request) async {
        do {
            let value: Any
            switch r.op {
            case "states":
                value = sessions.values.map { state($0) }
            case "archive", "refreshArchive":
                value = try await archive(refresh: r.op == "refreshArchive")
            case "panel":
                if let id = r.device { sessions[id]?.useSharedPanel(r.value) }
                value = true
            default:
                guard !busy else { throw MirageError.invalid("另一个设备操作尚未完成") }
                busy = true
                defer { busy = false }
                value = try await perform(r)
            }
            pipe.send(["id": r.id, "value": value])
        } catch {
            pipe.send(["id": r.id, "error": error.localizedDescription])
        }
    }

    private func state(_ s: DeviceSession) -> Object {
        var result: Object = ["id": s.deviceID.uuidString, "state": s.state.title,
            "pid": Int(s.pid ?? 0), "port": s.bluetoothPort ?? 0,
            "console": s.consoleConnected, "panel": s.panelName ?? "",
            "error": s.lastError ?? "", "ready": s.endpointsReadyMS ?? 0]
        switch s.shell {
        case .ready: result["shell"] = "已就绪"
        case .injecting: result["shell"] = "启动中"
        case .failed(let reason): result["shell"] = reason
        case .disabled: result["shell"] = "已关闭"
        case .unavailable: result["shell"] = "不可用"
        }
        return result
    }

    private func session(_ id: UUID) -> DeviceSession {
        if let current = sessions[id] { return current }
        let session = DeviceSession(deviceID: id, library: library)
        sessions[id] = session
        session.observeConsole { [pipe] data in
            pipe.send(["device": id.uuidString, "console": data.base64EncodedString()])
        }
        return session
    }

    // 目录刷新不占用设备操作锁，下载期间仍可操作已有设备。
    private func archive(refresh: Bool) async throws -> Object {
        let client = FirmwareArchiveClient(library: library)
        let releases: [ArchiveRelease]
        let fetched: Date
        if refresh {
            guard !refreshingArchive else { throw MirageError.invalid("固件目录正在刷新") }
            refreshingArchive = true
            defer { refreshingArchive = false }
            releases = try await client.fetch()
            fetched = Date()
        } else if let cached = client.cached() {
            (releases, fetched) = cached
        } else {
            return ["updated": 0, "entries": [] as [Object]]
        }
        let profiles = library.profiles()
        let entries: [Object] = releases.map { release in
            let profile = profiles.first { $0.runs(product: release.product) }
            let full = release.fullPackage
            return [
                "tag": release.tag, "product": release.product, "model": release.marketingName,
                "version": release.version, "notes": release.notes,
                "published": Int(release.publishedAt.timeIntervalSince1970),
                "hardware": profile.map { $0.name + " · " + $0.chip } ?? "",
                "name": full?.name ?? "", "size": full?.size ?? 0,
                "sha256": full?.sha256 ?? "", "url": full?.downloadURL.absoluteString ?? ""
            ]
        }
        return ["updated": Int(fetched.timeIntervalSince1970), "entries": entries]
    }

    private func catalog() -> Object {
        let devices: [Object] = library.devices().map { d in
            let p = library.profile(d.profileID)
            let paths = library.paths(for: d)
            let buttons = p?.buttons.map { ["key": $0.qcode, "title": $0.title] } ?? []
            return ["id": d.id.uuidString, "name": d.name, "profile": d.profileID,
                    "model": p?.name ?? d.profileID, "chip": p?.chip ?? "",
                    "width": p?.screen.width ?? 0, "height": p?.screen.height ?? 0,
                    "circle": p?.screen.shape == .circle, "radius": p?.screen.cornerRadius ?? 0,
                    "storage": p?.storage.kindTitle ?? "", "buttons": buttons,
                    "version": library.firmware(d.firmwareID)?.version ?? "缺少固件",
                    "root": paths.root.path, "serial": d.identity.serial, "address": d.identity.bluetoothAddress,
                    "shell": d.options.shell, "bluetooth": d.options.bluetoothBridge,
                    "live": RuntimeRecord.live(at: paths.runtimeFile) != nil]
        }
        let firmware: [Object] = library.firmwares().map { f in
            ["id": f.id, "title": f.marketingName + "  ·  " + f.version, "size": f.totalSize,
             "profiles": library.profiles(for: f).map { ["key": $0.id, "title": $0.name] }]
        }
        return ["devices": devices, "firmware": firmware, "root": library.root.path]
    }

    private func perform(_ r: Request) async throws -> Any {
        switch r.op {
        case "catalog": return catalog()
        case "import":
            let fw = try await FirmwareImporter(library: library).importPackage(at: URL(fileURLWithPath: r.value))
            return fw.id
        case "create": return try await create(r)
        case "removeFirmware":
            guard library.firmwares().contains(where: { $0.id == r.value }) else { throw MirageError.invalid("未找到固件") }
            try library.deleteFirmware(r.value)
            return true
        default: break
        }
        guard let id = r.device, let device = library.device(id) else { throw MirageError.notFound("找不到设备") }
        let s = session(id)
        switch r.op {
        case "open":
            if s.state == .stopped, RuntimeRecord.live(at: library.paths(for: device).runtimeFile) != nil {
                guard await s.attachIfRunning() else { throw MirageError.process(s.lastError ?? "无法连接运行中的设备") }
            }
        case "boot": try await s.start()
        case "stop": try await s.shutdown()
        case "restart": try await s.restart()
        case "pause": await s.pause()
        case "resume": await s.resume()
        case "button": await s.press(r.value)
        case "console":
            guard s.consoleConnected else { throw MirageError.invalid("控制台尚未连接") }
            s.run(r.value)
        case "astrobox": return try s.astroboxConnectURL().absoluteString
        case "save", "delete":
            guard !s.state.isActive else { throw MirageError.invalid("请先关闭设备") }
            try update(device, r)
            if r.op == "delete" { sessions[id] = nil }
            return true
        default: return try await manageFiles(r, device, s)
        }
        return state(s)
    }

    private func update(_ device: VirtualDevice, _ r: Request) throws {
        let paths = library.paths(for: device)
        let lock = try DeviceLaunchLock.acquire(for: paths)
        defer { lock.release() }
        if r.op == "delete" {
            try library.deleteDevice(device.id, whileHolding: lock)
            return
        }
        guard var current = library.device(device.id), !r.value.isEmpty,
              RuntimeRecord.live(at: paths.runtimeFile) == nil else { throw MirageError.invalid("设备已变更或名称无效") }
        current.name = r.value
        current.options.shell = r.shell ?? current.options.shell
        current.options.bluetoothBridge = r.bluetooth ?? current.options.bluetoothBridge
        try library.saveDevice(current, whileHolding: lock)
    }

    private func create(_ r: Request) async throws -> String {
        guard let f = library.firmwares().first(where: { $0.id == r.key }),
              let p = library.profiles(for: f).first(where: { $0.id == r.volume }) else {
            throw MirageError.invalid("请选择匹配的固件与机型")
        }
        var d = try library.makeDevice(name: r.value.isEmpty ? nil : r.value, firmware: f, profile: p,
            options: RuntimeOptions(shell: r.shell ?? true, bluetoothBridge: r.bluetooth ?? true))
        let paths = library.paths(for: d)
        do {
            let lock = try DeviceLaunchLock.acquire(for: paths)
            defer { lock.release() }
            try library.saveDevice(d, whileHolding: lock)
        }
        do {
            try await DeviceStorage(library: library).provision(&d)
        } catch {
            if let lock = try? DeviceLaunchLock.acquire(for: paths) {
                defer { lock.release() }
                try? library.deleteDevice(d.id, whileHolding: lock)
            }
            throw error
        }
        return d.id.uuidString
    }
}
