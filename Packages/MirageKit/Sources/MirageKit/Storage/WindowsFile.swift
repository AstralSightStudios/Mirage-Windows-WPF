import Foundation

#if os(Windows)
import WinSDK

typealias ImageSource = HANDLE
extension FileHandle {
    var imageSource: ImageSource { _handle }
}

func imageHandle(_ fd: Int32) -> HANDLE {
    HANDLE(bitPattern: _get_osfhandle(fd))!
}

func pread(_ handle: HANDLE, _ buffer: UnsafeMutableRawPointer, _ count: Int, _ offset: Int64) -> Int {
    var position = OVERLAPPED()
    position.Offset = DWORD(truncatingIfNeeded: offset)
    position.OffsetHigh = DWORD(truncatingIfNeeded: offset >> 32)
    var n: DWORD = 0
    return ReadFile(handle, buffer, DWORD(clamping: count), &n, &position) ? Int(n) : -1
}

func pread(_ fd: Int32, _ buffer: UnsafeMutableRawPointer, _ count: Int, _ offset: Int64) -> Int {
    pread(imageHandle(fd), buffer, count, offset)
}

func pwrite(_ fd: Int32, _ buffer: UnsafeRawPointer, _ count: Int, _ offset: Int64) -> Int {
    var position = OVERLAPPED()
    position.Offset = DWORD(truncatingIfNeeded: offset)
    position.OffsetHigh = DWORD(truncatingIfNeeded: offset >> 32)
    var n: DWORD = 0
    guard WriteFile(imageHandle(fd), buffer, DWORD(clamping: count), &n, &position) else {
        errno = EIO
        return -1
    }
    return Int(n)
}

func ftruncate(_ fd: Int32, _ size: Int64) -> Int32 {
    _chsize_s(fd, size)
}

/// 目录句柄禁止重命名。持有期间，锁文件和暂存文件的父目录保持不变。
final class WindowsDirectory {
    let handle: HANDLE
    let url: URL

    init(_ url: URL) throws {
        let h = url.path.withCString(encodedAs: UTF16.self) {
            CreateFileW($0, DWORD(FILE_READ_ATTRIBUTES), DWORD(FILE_SHARE_READ | FILE_SHARE_WRITE),
                        nil, DWORD(OPEN_EXISTING), DWORD(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT), nil)
        }
        guard let h, h != INVALID_HANDLE_VALUE else { throw WindowsFile.error(url) }
        var info = BY_HANDLE_FILE_INFORMATION()
        guard GetFileInformationByHandle(h, &info),
              info.dwFileAttributes & DWORD(FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT) == DWORD(FILE_ATTRIBUTE_DIRECTORY) else {
            CloseHandle(h)
            throw MirageError.invalid("Invalid library directory: \(url.path)")
        }
        handle = h
        self.url = url
    }

    deinit { CloseHandle(handle) }
}

final class WindowsFile {
    enum Mode { case read, probe, stage, publish, lock, remove }
    let fd: Int32
    let url: URL
    private let directory: WindowsDirectory
    var handle: HANDLE { imageHandle(fd) }

    static func error(_ url: URL) -> MirageError {
        let code = GetLastError()
        return .io("Cannot access \(url.lastPathComponent) (Windows \(code))")
    }

    private init(_ fd: Int32, url: URL, directory: WindowsDirectory) {
        self.fd = fd
        self.url = url
        self.directory = directory
    }

    deinit { _close(fd) }

    static func exists(_ url: URL) throws -> Bool {
        let attributes = url.path.withCString(encodedAs: UTF16.self) { GetFileAttributesW($0) }
        if attributes != INVALID_FILE_ATTRIBUTES { return true }
        let code = GetLastError()
        if code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND { return false }
        throw error(url)
    }

    static func open(_ url: URL, mode: Mode = .read) throws -> WindowsFile? {
        let directory = try WindowsDirectory(url.deletingLastPathComponent())
        let access: DWORD
        let share: DWORD
        let creation: DWORD
        switch mode {
        case .read, .probe:
            access = GENERIC_READ
            share = mode == .probe ? 0 : DWORD(FILE_SHARE_READ | FILE_SHARE_DELETE)
            creation = DWORD(OPEN_EXISTING)
        case .lock:
            access = GENERIC_READ | DWORD(GENERIC_WRITE)
            share = 0
            creation = DWORD(OPEN_ALWAYS)
        case .stage, .publish:
            access = GENERIC_READ | DWORD(GENERIC_WRITE | DELETE)
            share = 0
            creation = mode == .stage ? DWORD(CREATE_NEW) : DWORD(OPEN_EXISTING)
        case .remove:
            access = GENERIC_READ | DWORD(DELETE)
            share = 0
            creation = DWORD(OPEN_EXISTING)
        }
        let h = url.path.withCString(encodedAs: UTF16.self) {
            CreateFileW($0, access, share, nil, creation, DWORD(FILE_FLAG_OPEN_REPARSE_POINT), nil)
        }
        guard let h, h != INVALID_HANDLE_VALUE else {
            if mode == .read && GetLastError() == ERROR_FILE_NOT_FOUND { return nil }
            throw error(url)
        }
        var info = BY_HANDLE_FILE_INFORMATION()
        guard GetFileType(h) == FILE_TYPE_DISK, GetFileInformationByHandle(h, &info),
              info.dwFileAttributes & DWORD(FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT) == 0,
              info.nNumberOfLinks == 1 else {
            CloseHandle(h)
            throw MirageError.invalid("Expected a regular file without links: \(url.path)")
        }
        let flags = _O_BINARY | _O_NOINHERIT | (mode == .read || mode == .probe || mode == .remove ? _O_RDONLY : _O_RDWR)
        let fd = _open_osfhandle(Int(bitPattern: h), flags)
        guard fd >= 0 else {
            CloseHandle(h)
            throw MirageError.io("Cannot open file descriptor for \(url.lastPathComponent)")
        }
        return WindowsFile(fd, url: url, directory: directory)
    }

    static func require(_ url: URL, mode: Mode = .read) throws -> WindowsFile {
        guard let file = try open(url, mode: mode) else { throw MirageError.notFound(url.path) }
        return file
    }

    // Windows 上 Foundation 会接管传入的描述符。保留原件供事务校验、提交或删除。
    static func duplicateHandle(_ descriptor: Int32) throws -> FileHandle {
        let copy = _dup(descriptor)
        guard copy >= 0 else { throw MirageError.io("Cannot duplicate file descriptor") }
        return FileHandle(fileDescriptor: copy, closeOnDealloc: true)
    }

    static func size(_ h: HANDLE) throws -> Int64 {
        var size = LARGE_INTEGER()
        guard GetFileSizeEx(h, &size) else { throw MirageError.io("Cannot read image size") }
        return size.QuadPart
    }

    var allocated: Int64 {
        get throws {
            var info = FILE_STANDARD_INFO()
            guard GetFileInformationByHandleEx(handle, FileStandardInfo, &info, DWORD(MemoryLayout<FILE_STANDARD_INFO>.size)) else {
                throw Self.error(url)
            }
            return info.AllocationSize.QuadPart
        }
    }

    func verifyPath() throws {
        let named = try Self.require(url)
        var a = BY_HANDLE_FILE_INFORMATION(), b = BY_HANDLE_FILE_INFORMATION()
        guard GetFileInformationByHandle(handle, &a), GetFileInformationByHandle(named.handle, &b),
              a.dwVolumeSerialNumber == b.dwVolumeSerialNumber,
              a.nFileIndexHigh == b.nFileIndexHigh, a.nFileIndexLow == b.nFileIndexLow else {
            throw MirageError.io("File changed during operation: \(url.lastPathComponent)")
        }
    }

    func remove() throws {
        var remove = WindowsBool(true)
        guard SetFileInformationByHandle(handle, FileDispositionInfo, &remove, DWORD(MemoryLayout<WindowsBool>.size)) else {
            throw Self.error(url)
        }
    }

    /// 同目录按句柄发布，已有读者可继续使用原来的镜像。
    func publish(to target: URL, replacing: Bool) throws {
        guard FlushFileBuffers(handle) else { throw Self.error(url) }
        let name = Array(target.path.replacingOccurrences(of: "/", with: "\\").utf16)
        guard let offset = MemoryLayout<FILE_RENAME_INFO>.offset(of: \.FileName) else {
            throw MirageError.io("Cannot determine the Windows rename buffer layout")
        }
        let length = name.count * MemoryLayout<WCHAR>.size
        let bytes = max(MemoryLayout<FILE_RENAME_INFO>.size, offset + length + MemoryLayout<WCHAR>.size)
        let raw = UnsafeMutableRawPointer.allocate(byteCount: bytes, alignment: MemoryLayout<FILE_RENAME_INFO>.alignment)
        defer { raw.deallocate() }
        let info = raw.bindMemory(to: FILE_RENAME_INFO.self, capacity: 1)
        info.initialize(to: FILE_RENAME_INFO())
        info.pointee.Flags = replacing ? DWORD(FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS) : 0
        info.pointee.FileNameLength = DWORD(length)
        name.withUnsafeBytes { raw.advanced(by: offset).copyMemory(from: $0.baseAddress!, byteCount: length) }
        // Windows 还会按以空字符结尾的路径读取文件名。
        raw.storeBytes(of: WCHAR(0), toByteOffset: offset + length, as: WCHAR.self)
        guard SetFileInformationByHandle(handle, FileRenameInfoEx, raw, DWORD(bytes)) else {
            throw Self.error(target)
        }
    }
}
#else
typealias ImageSource = Int32
extension FileHandle {
    var imageSource: ImageSource { fileDescriptor }
}
#endif
