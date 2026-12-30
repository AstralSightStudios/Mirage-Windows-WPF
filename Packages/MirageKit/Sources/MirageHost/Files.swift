import Foundation
import MirageKit

extension DeviceHost {
    func manageFiles(_ r: Request, _ d: VirtualDevice, _ s: DeviceSession) async throws -> Any {
        if r.op == "volumes" {
            if s.state.isActive { return [["key": "live", "title": "设备文件系统"]] }
            return try DeviceFiles.offlineVolumes(library: library, deviceID: d.id).map {
                ["key": $0.name, "title": $0.title + ($0.writable ? "" : "  (只读)")]
            }
        }
        guard let volume = r.volume, let path = r.path, path.hasPrefix("/") else {
            throw MirageError.invalid("请选择分区和绝对路径")
        }
        let action: (GuestFileSystem) async throws -> [Object] = { [library] fs in
            switch r.op {
            case "ls":
                return try await fs.list(path).map {
                    ["name": $0.name, "path": $0.path, "directory": $0.isDirectory, "size": $0.size]
                }
            case "get":
                let output = URL(fileURLWithPath: r.value)
                try library.validateHostOutputDestination(output)
                let bytes = try await fs.read(path)
                try bytes.write(to: output, options: .atomic)
            case "put":
                try await fs.write(path, data: Data(contentsOf: URL(fileURLWithPath: r.value)))
            case "mkdir": try await fs.createDirectory(path)
            case "rm":
                guard path != "/" else { throw MirageError.invalid("不能删除根目录") }
                try await fs.remove(path)
            default: throw MirageError.invalid("未知操作")
            }
            return []
        }
        if volume == "live" {
            guard let p = library.profile(d.profileID), s.consoleConnected, case .ready = s.shell else {
                throw MirageError.invalid("设备终端尚未就绪，可在关机后浏览离线分区")
            }
            let fs = ShellFileSystem(session: s, unstatable: DeviceFiles.unstatableDirectories(profile: p))
            try await fs.connect()
            return try await action(fs)
        }
        return try await DeviceFiles.withOfflineFileSystem(library: library, deviceID: d.id,
            volumeName: volume) { fs in try await action(fs) }
    }
}
