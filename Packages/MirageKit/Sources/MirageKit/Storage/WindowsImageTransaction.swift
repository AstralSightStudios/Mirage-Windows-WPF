#if os(Windows)
import Foundation

extension ManagedImageTransaction {
    static func size(of descriptor: Int32) throws -> Int64 {
        try WindowsFile.size(imageHandle(descriptor))
    }

    static func validateDeviceDirectory(library: MirageLibrary, device: VirtualDevice,
                                        whileHoldingDevice deviceLock: DeviceLaunchLock,
                                        whileHoldingProfile profileLock: ProfileLaunchLock) throws {
        try validateAuthority(library: library, device: device, deviceLock: deviceLock, profileLock: profileLock)
        _ = try WindowsDirectory(library.deviceDirectory(device.id))
    }

    static func exists(library: MirageLibrary, device: VirtualDevice, role: DeviceStorage.ImageFile.Role,
                       whileHoldingDevice deviceLock: DeviceLaunchLock,
                       whileHoldingProfile profileLock: ProfileLaunchLock) throws -> Bool {
        try validateAuthority(library: library, device: device,
                              deviceLock: deviceLock, profileLock: profileLock, role: role)
        return try WindowsFile.open(library.deviceDirectory(device.id).appendingPathComponent(imageName(role))) != nil
    }

    static func withRead<T>(library: MirageLibrary, device: VirtualDevice, role: DeviceStorage.ImageFile.Role,
                            whileHoldingDevice deviceLock: DeviceLaunchLock,
                            whileHoldingProfile profileLock: ProfileLaunchLock,
                            body: (Int32, Int64) throws -> T) throws -> T {
        try validateAuthority(library: library, device: device,
                              deviceLock: deviceLock, profileLock: profileLock, role: role)
        let file = try WindowsFile.require(library.deviceDirectory(device.id).appendingPathComponent(imageName(role)))
        return try withExtendedLifetime(file) { try body(file.fd, size(of: file.fd)) }
    }

    static func create(library: MirageLibrary, device: VirtualDevice,
                       role: DeviceStorage.ImageFile.Role, expectedSize: Int64,
                       whileHoldingDevice deviceLock: DeviceLaunchLock,
                       whileHoldingProfile profileLock: ProfileLaunchLock,
                       body: (Int32) throws -> Void) throws {
        guard expectedSize > 0 else { throw MirageError.invalid("Managed image size must be positive") }
        try validateAuthority(library: library, device: device,
                              deviceLock: deviceLock, profileLock: profileLock, role: role)
        let target = library.deviceDirectory(device.id).appendingPathComponent(imageName(role))
        guard try WindowsFile.open(target) == nil else { throw MirageError.invalid("Image already exists") }
        let update = try StagedUpdate(target: target, original: nil)
        defer { update.close() }
        try body(update.descriptor)
        try update.publish(expectedSize: expectedSize)
    }

    final class StagedUpdate {
        private let target: URL
        private let original: WindowsFile?
        private let stage: WindowsFile
        private var published = false
        var descriptor: Int32 { stage.fd }

        init(target: URL, original: WindowsFile?) throws {
            self.target = target
            self.original = original
            let url = target.deletingLastPathComponent()
                .appendingPathComponent(".\(target.lastPathComponent).stage-\(UUID().uuidString)")
            stage = try WindowsFile.require(url, mode: .stage)
        }

        static func open(library: MirageLibrary, device: VirtualDevice, role: DeviceStorage.ImageFile.Role,
                         deviceLock: DeviceLaunchLock, profileLock: ProfileLaunchLock) throws -> StagedUpdate {
            try validateAuthority(library: library, device: device,
                                  deviceLock: deviceLock, profileLock: profileLock, role: role)
            let url = library.deviceDirectory(device.id).appendingPathComponent(imageName(role))
            let source = try WindowsFile.require(url)
            let update = try StagedUpdate(target: url, original: source)
            do {
                try copy(from: source.fd, size: size(of: source.fd), to: update.descriptor)
                return update
            } catch {
                update.close()
                throw error
            }
        }

        func publish(expectedSize: Int64?) throws {
            let required = try expectedSize ?? original.map { try size(of: $0.fd) }
            guard let required, try size(of: descriptor) == required else {
                throw MirageError.io("Unexpected staged image size")
            }
            try Task.checkCancellation()
            try original?.verifyPath()
            try stage.publish(to: target, replacing: original != nil)
            published = true
        }

        func close() {
            if !published { try? stage.remove() }
        }
    }
}

enum StandaloneImageAccess {
    static func makeStagingDirectory() throws -> URL {
        let directory = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false)
        return directory
    }

    static func withExclusiveOutput(at url: URL, library: MirageLibrary, body: (Int32) throws -> Void) throws {
        try library.validateHostOutputDestination(url)
        let stage = try ManagedImageTransaction.StagedUpdate(target: url, original: nil)
        defer { stage.close() }
        try body(stage.descriptor)
        try stage.publish(expectedSize: ManagedImageTransaction.size(of: stage.descriptor))
    }

    static func writeAll(_ descriptor: Int32, data: Data, offset: Int64) throws {
        try ImageBuilder.writeAll(to: descriptor, data: data, offset: offset)
    }

    static func stageExternalFile(_ source: URL, in staging: URL, name: String, library: MirageLibrary) throws -> URL {
        let target = staging.appendingPathComponent(name)
        try copyExternalFile(source, to: target, library: library)
        return target
    }

    static func stageExternalTree(_ source: URL, in staging: URL, name: String, library: MirageLibrary) throws -> URL {
        try library.validateHostOutputDestination(source)
        let directory = try WindowsDirectory(source)
        let target = staging.appendingPathComponent(name, isDirectory: true)
        try FileManager.default.createDirectory(at: target, withIntermediateDirectories: false)
        try withExtendedLifetime(directory) {
            for item in try FileManager.default.contentsOfDirectory(at: source, includingPropertiesForKeys: [.isDirectoryKey]) {
                if try item.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true {
                    _ = try stageExternalTree(item, in: target, name: item.lastPathComponent, library: library)
                } else {
                    _ = try stageExternalFile(item, in: target, name: item.lastPathComponent, library: library)
                }
            }
        }
        return target
    }

    static func copyExternalFile(_ source: URL, to destination: URL, library: MirageLibrary) throws {
        try library.validateHostOutputDestination(source)
        let input = try WindowsFile.require(source)
        try withExclusiveOutput(at: destination, library: library) { fd in
            try ManagedImageTransaction.copy(from: input.fd, size: WindowsFile.size(input.handle), to: fd)
        }
    }

    static func publish(_ source: URL, at destination: URL, library: MirageLibrary) throws {
        try copyExternalFile(source, to: destination, library: library)
    }
}
#endif
