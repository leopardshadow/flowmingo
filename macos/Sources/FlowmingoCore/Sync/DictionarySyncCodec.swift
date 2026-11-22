import Foundation

/// Cross-platform ISO-8601 JSON codec & GitHub Gist API DTOs for personal dictionary sync.
public enum DictionarySyncCodec {
    public static func encodeEntries(_ entries: [DictionaryEntry]) throws -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .custom { date, dateEncoder in
            var container = dateEncoder.singleValueContainer()
            try container.encode(formatISO8601(date))
        }
        let data = try encoder.encode(entries)
        guard let jsonString = String(bytes: data, encoding: .utf8) else {
            throw DictionarySyncError(kind: .invalidResponse, message: "Failed to encode dictionary JSON as UTF-8")
        }
        return jsonString
    }

    public static func decodeEntries(from data: Data) throws -> [DictionaryEntry] {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { dateDecoder in
            let container = try dateDecoder.singleValueContainer()
            let raw = try container.decode(String.self)
            guard let date = parseISO8601(raw) else {
                throw DecodingError.dataCorruptedError(
                    in: container,
                    debugDescription: "Invalid ISO-8601 date string: \(raw)"
                )
            }
            return date
        }
        return try decoder.decode([DictionaryEntry].self, from: data)
    }

    public static func formatISO8601(_ date: Date) -> String {
        let totalMillis = DictionarySyncMerger.epochMillis(date)
        let wholeSeconds = totalMillis >= 0 ? totalMillis / 1000 : (totalMillis - 999) / 1000
        let millisPart = Int(totalMillis - (wholeSeconds * 1000))

        let formatter = ISO8601DateFormatter()
        formatter.timeZone = TimeZone(secondsFromGMT: 0)
        formatter.formatOptions = [.withInternetDateTime]
        let base = formatter.string(from: Date(timeIntervalSince1970: TimeInterval(wholeSeconds)))
        let millisSuffix = String(format: ".%03dZ", millisPart)
        if base.hasSuffix("Z") {
            return String(base.dropLast()) + millisSuffix
        }
        return base + millisSuffix
    }

    public static func parseISO8601(_ raw: String) -> Date? {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            return nil
        }

        let fractionalFormatter = ISO8601DateFormatter()
        fractionalFormatter.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        if let normalized = normalizeFractionalSeconds(trimmed),
           let date = fractionalFormatter.date(from: normalized) {
            return date
        }

        if let date = fractionalFormatter.date(from: trimmed) {
            return date
        }

        let standardFormatter = ISO8601DateFormatter()
        standardFormatter.formatOptions = [.withInternetDateTime]
        if let date = standardFormatter.date(from: trimmed) {
            return date
        }

        return nil
    }

    static func makeGistDecoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { dateDecoder in
            let container = try dateDecoder.singleValueContainer()
            let raw = try container.decode(String.self)
            guard let date = parseISO8601(raw) else {
                throw DecodingError.dataCorruptedError(
                    in: container,
                    debugDescription: "Invalid GitHub ISO-8601 date string: \(raw)"
                )
            }
            return date
        }
        return decoder
    }

    /// Normalizes arbitrary-precision fractional seconds (e.g. .NET 7-digit ticks or 1-digit tenths) to 3 digits.
    private static func normalizeFractionalSeconds(_ raw: String) -> String? {
        guard let dotIndex = raw.firstIndex(of: ".") else {
            return nil
        }
        let afterDot = raw.index(after: dotIndex)
        var fractionEnd = afterDot
        while fractionEnd < raw.endIndex, raw[fractionEnd].isNumber {
            fractionEnd = raw.index(after: fractionEnd)
        }
        guard fractionEnd > afterDot else {
            return nil
        }

        let digits = String(raw[afterDot..<fractionEnd])
        let millis: String
        if digits.count >= 3 {
            millis = String(digits.prefix(3))
        } else {
            millis = digits + String(repeating: "0", count: 3 - digits.count)
        }

        return String(raw[..<afterDot]) + millis + String(raw[fractionEnd...])
    }
}

struct GitHubGistSummary: Decodable, Sendable {
    let id: String
    let isPublic: Bool
    let updatedAt: Date?
    let files: [String: GitHubGistFile]

    enum CodingKeys: String, CodingKey {
        case id
        case isPublic = "public"
        case updatedAt = "updated_at"
        case files
    }
}

struct GitHubGistFile: Decodable, Sendable {
    let filename: String?
    let content: String?
    let truncated: Bool?
    let rawURL: String?

    enum CodingKeys: String, CodingKey {
        case filename
        case content
        case truncated
        case rawURL = "raw_url"
    }
}

struct GitHubCreateGistPayload: Encodable, Sendable {
    let description: String
    let isPublic: Bool
    let files: [String: GitHubGistFileUpdate]

    enum CodingKeys: String, CodingKey {
        case description
        case isPublic = "public"
        case files
    }
}

struct GitHubUpdateGistPayload: Encodable, Sendable {
    let description: String?
    let files: [String: GitHubGistFileUpdate]
}

struct GitHubGistFileUpdate: Encodable, Sendable {
    let content: String
}
