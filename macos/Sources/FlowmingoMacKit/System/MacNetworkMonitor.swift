#if os(macOS)
import FlowmingoCore
import Foundation
import Network

/// Monitors macOS network reachability via NWPathMonitor and triggers immediate retry recovery
/// on offline -> online transitions.
public final class MacNetworkMonitor: @unchecked Sendable {
    private let coordinator: DictationCoordinator
    private let queue = DispatchQueue(label: "com.flowmingo.network-monitor", qos: .utility)
    private let lock = NSLock()
    private var monitor: NWPathMonitor?
    private var lastConnectivity: NetworkConnectivity?
    private let onStatusChange: (@Sendable (NetworkConnectivity) -> Void)?

    public init(
        coordinator: DictationCoordinator,
        onStatusChange: (@Sendable (NetworkConnectivity) -> Void)? = nil
    ) {
        self.coordinator = coordinator
        self.onStatusChange = onStatusChange
    }

    deinit {
        stop()
    }

    public func start() {
        let newMonitor = NWPathMonitor()
        let shouldStart = withLock { () -> Bool in
            guard monitor == nil else {
                return false
            }
            monitor = newMonitor
            return true
        }
        guard shouldStart else {
            return
        }

        newMonitor.pathUpdateHandler = { [weak self] path in
            self?.handlePathUpdate(path)
        }
        newMonitor.start(queue: queue)
    }

    public func stop() {
        let existing = withLock { () -> NWPathMonitor? in
            let current = monitor
            monitor = nil
            return current
        }
        existing?.pathUpdateHandler = nil
        existing?.cancel()
    }

    private func handlePathUpdate(_ path: NWPath) {
        let nextConnectivity: NetworkConnectivity = path.status == .satisfied ? .online : .offline
        let previousConnectivity = withLock { () -> NetworkConnectivity? in
            let previous = lastConnectivity
            lastConnectivity = nextConnectivity
            return previous
        }

        onStatusChange?(nextConnectivity)

        let coordinatorRef = coordinator
        if previousConnectivity == .offline && nextConnectivity == .online {
            Task {
                _ = await coordinatorRef.handleNetworkBecameReachable()
            }
        } else if previousConnectivity != nextConnectivity {
            Task {
                _ = await coordinatorRef.handleConnectivityChange(nextConnectivity)
            }
        }
    }

    private func withLock<T>(_ body: () -> T) -> T {
        lock.lock()
        defer { lock.unlock() }
        return body()
    }
}
#endif
