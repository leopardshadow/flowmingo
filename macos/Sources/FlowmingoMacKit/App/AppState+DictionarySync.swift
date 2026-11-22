#if os(macOS)
import FlowmingoCore
import Foundation

extension AppState {
    public func refreshGistTokenStatus() {
        let token = (try? keychainStore.loadGistToken()) ?? ""
        hasGistToken = !token.isEmpty
    }

    public func saveGistToken(_ token: String) throws {
        let trimmed = token.trimmingCharacters(in: .whitespacesAndNewlines)
        try keychainStore.saveGistToken(trimmed)
        hasGistToken = !trimmed.isEmpty
        dictionarySyncStatus = hasGistToken
            ? "GitHub Token 已安全儲存於 Keychain。"
            : "已清除 GitHub Token。"
    }

    public func clearGistToken() throws {
        try keychainStore.deleteGistToken()
        hasGistToken = false
        dictionarySyncStatus = "已清除 GitHub Token。"
    }

    public func updateGistId(_ newGistId: String) {
        let trimmed = newGistId.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed != gistId else {
            return
        }
        gistId = trimmed
        gistLastETag = ""
        let defaults = UserDefaults.standard
        defaults.set(trimmed, forKey: DefaultsKey.gistId)
        defaults.set("", forKey: DefaultsKey.gistLastETag)
    }

    public func updateGistAutoSyncEnabled(_ enabled: Bool) {
        gistAutoSyncEnabled = enabled
        UserDefaults.standard.set(enabled, forKey: DefaultsKey.gistAutoSyncEnabled)
    }

    public func syncDictionaryNow() async {
        await performDictionarySync(manual: true)
    }

    public func runScheduledDictionarySyncTick() async {
        guard gistAutoSyncEnabled, isOnline else {
            return
        }
        let token = (try? keychainStore.loadGistToken()) ?? ""
        hasGistToken = !token.isEmpty
        guard !token.isEmpty else {
            return
        }
        await performDictionarySync(manual: false)
    }

    func runStartupDictionarySyncIfNeeded() async {
        await runScheduledDictionarySyncTick()
    }

    func startDictionarySyncLoop() {
        dictionarySyncLoopTask?.cancel()
        let intervalSeconds = max(60, Int(gistSyncIntervalSeconds.rounded()))
        dictionarySyncLoopTask = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(for: .seconds(intervalSeconds))
                if Task.isCancelled {
                    break
                }
                guard let self else {
                    break
                }
                await self.runScheduledDictionarySyncTick()
            }
        }
    }

    private func performDictionarySync(manual: Bool) async {
        guard let engine = dictionarySyncEngine else {
            if manual {
                dictionarySyncStatus = "本機資料庫尚未初始化，無法同步。"
            }
            return
        }

        let token = (try? keychainStore.loadGistToken()) ?? ""
        hasGistToken = !token.isEmpty
        guard !token.isEmpty else {
            if manual {
                dictionarySyncStatus = DictionarySyncErrorKind.missingToken.userFacingSummary
            }
            return
        }

        if !isOnline && !manual {
            return
        }

        isDictionarySyncing = true
        if manual {
            dictionarySyncStatus = "正在與 GitHub Gist 同步…"
        }
        defer {
            isDictionarySyncing = false
        }

        let config = GistSyncConfiguration(
            token: token,
            gistId: gistId.isEmpty ? nil : gistId,
            lastETag: gistLastETag.isEmpty ? nil : gistLastETag
        )

        do {
            let result = try await engine.sync(configuration: config, forcePull: manual)
            applyDictionarySyncResult(result)
            if result.didPullRemoteChanges || result.didPushLocalChanges || result.createdNewGist {
                await refreshDictionary()
            }
        } catch let error as DictionarySyncError {
            if manual || !error.kind.isRetryable {
                dictionarySyncStatus = error.kind.userFacingSummary
            }
        } catch {
            if manual {
                dictionarySyncStatus = "同步失敗：\(error.localizedDescription)"
            }
        }
    }

    private func applyDictionarySyncResult(_ result: DictionarySyncResult) {
        let defaults = UserDefaults.standard
        if gistId != result.gistId {
            gistId = result.gistId
            defaults.set(result.gistId, forKey: DefaultsKey.gistId)
        }
        if let eTag = result.eTag {
            gistLastETag = eTag
            defaults.set(eTag, forKey: DefaultsKey.gistLastETag)
        }
        lastDictionarySyncAt = result.syncedAt
        defaults.set(result.syncedAt, forKey: DefaultsKey.gistLastSyncedAt)

        if result.createdNewGist {
            dictionarySyncStatus = "已建立 Secret Gist 並同步 \(result.activeEntryCount) 筆詞條"
        } else if result.skippedDueToNotModified {
            dictionarySyncStatus = "已是最新（\(result.activeEntryCount) 筆詞條）"
        } else {
            dictionarySyncStatus = "已同步 \(result.activeEntryCount) 筆詞條"
        }
    }
}
#endif
