import Foundation

/// Messages between the app and the broadcast extension. They carry no data: the details are in `RecorderFolder`.
public enum RecorderSignal: String, Sendable {
    case saveClip
    case settingsChanged
    case statusChanged
    case stop

    fileprivate var name: CFString { "net.gamesgg.rawr.\(rawValue)" as CFString }

    public func post() {
        CFNotificationCenterPostNotification(
            CFNotificationCenterGetDarwinNotifyCenter(), CFNotificationName(name), nil, nil, true)
    }
}

/// Listens for a signal for as long as it is kept alive.
public final class SignalObserver {
    private let handler: @Sendable () -> Void

    public init(_ signal: RecorderSignal, handler: @escaping @Sendable () -> Void) {
        self.handler = handler
        CFNotificationCenterAddObserver(
            CFNotificationCenterGetDarwinNotifyCenter(),
            Unmanaged.passUnretained(self).toOpaque(),
            { _, observer, _, _, _ in
                guard let observer else { return }
                Unmanaged<SignalObserver>.fromOpaque(observer).takeUnretainedValue().handler()
            },
            signal.name, nil, .deliverImmediately)
    }

    deinit {
        CFNotificationCenterRemoveEveryObserver(
            CFNotificationCenterGetDarwinNotifyCenter(), Unmanaged.passUnretained(self).toOpaque())
    }
}
