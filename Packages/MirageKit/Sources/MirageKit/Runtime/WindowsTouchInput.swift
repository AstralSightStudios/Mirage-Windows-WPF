#if os(Windows)
import Foundation

/// QMP 顺序发送触摸事件，连续移动只保留尚未发送的最新坐标。
final class WindowsTouchInput: @unchecked Sendable {
    private struct Event {
        let x: Double
        let y: Double
        let down: Bool?
    }

    private let qmp: QMPClient
    private let lock = NSLock()
    private var pressed = false
    private var pending: [Event] = []
    private var worker: Task<Void, Never>?
    private var nextTransition = ContinuousClock.now

    init(qmp: QMPClient) { self.qmp = qmp }

    func send(x: Double, y: Double, down: Bool) {
        lock.lock()
        defer { lock.unlock() }
        if !pressed && !down { return }
        let event = Event(x: x, y: y, down: pressed == down ? nil : down)
        pressed = down
        if event.down == nil, let last = pending.last, last.down == nil {
            pending[pending.count - 1] = event
        } else {
            pending.append(event)
        }
        if worker == nil {
            worker = Task.detached { await self.drain() }
        }
    }

    func cancel() {
        lock.lock()
        defer { lock.unlock() }
        pending.removeAll()
        worker?.cancel()
    }

    private func take() -> Event? {
        lock.lock()
        defer { lock.unlock() }
        guard !pending.isEmpty else {
            worker = nil
            return nil
        }
        return pending.removeFirst()
    }

    private func drain() async {
        while let event = take() {
            // Zinitix 从最后一次按住采样取抬起位置，WinUI 可能把末次移动合入抬起事件。
            if event.down == false {
                try? await qmp.touch(x: event.x, y: event.y, down: nil)
                nextTransition = max(nextTransition, .now + .milliseconds(20))
            }
            // 只限制按下与抬起的间距，拖动坐标随到随发。
            if event.down != nil && nextTransition > .now {
                try? await Task.sleep(until: nextTransition, clock: .continuous)
            }
            guard !Task.isCancelled else { return }
            try? await qmp.touch(x: event.x, y: event.y, down: event.down)
            if event.down != nil { nextTransition = .now + .milliseconds(60) }
        }
    }
}
#endif
