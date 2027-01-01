import AppKit
import AVFoundation

/// Sonidos de aviso. Los reproduce el sistema junto con la notificación, así que respetan los modos de concentración.
enum Sounds {
    static let none = "none", system = ""
    static let bundled = ["Arpa", "Campana", "Cristal", "Gota", "Horizonte", "Madera", "Marimba", "Pulso"]

    /// Donde macOS busca los sonidos de una app que no vienen en el paquete.
    private static let folder = URL.libraryDirectory.appendingPathComponent("Sounds")

    /// Los que ha añadido el usuario.
    static func own() -> [String] {
        let files = (try? FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil)) ?? []
        return files.filter { $0.pathExtension == "caf" }.map { $0.deletingPathExtension().lastPathComponent }.sorted()
    }

    /// Los propios llevan su extensión en el identificador, para distinguirlos de los incluidos.
    static func ownID(_ name: String) -> String { name + ".caf" }

    static func url(_ id: String) -> URL? {
        guard id != none, id != system else { return nil }
        if !id.hasSuffix(".caf") { return Bundle.main.url(forResource: id, withExtension: "wav") }
        let u = folder.appendingPathComponent(id)
        return FileManager.default.fileExists(atPath: u.path) ? u : nil
    }
    /// Nombre con el que lo busca el centro de notificaciones; nulo si es el del sistema o ya no existe.
    static func fileName(_ id: String) -> String? { url(id)?.lastPathComponent }

    private static var playing: NSSound?
    static func play(_ id: String) {
        playing?.stop()
        playing = url(id).flatMap { NSSound(contentsOf: $0, byReference: true) }
        playing?.play()
    }

    static func remove(_ name: String) { try? FileManager.default.removeItem(at: folder.appendingPathComponent(ownID(name))) }

    /// Copia un audio cualquiera en el formato que aceptan las notificaciones. macOS no reproduce los de más de 30 segundos.
    static func add(_ source: URL) throws -> String {
        let scoped = source.startAccessingSecurityScopedResource()
        defer { if scoped { source.stopAccessingSecurityScopedResource() } }
        let input = try AVAudioFile(forReading: source)
        let format = input.processingFormat
        guard input.length > 0, Double(input.length) / format.sampleRate < 30 else { throw SoundError.tooLong }
        guard let buffer = AVAudioPCMBuffer(pcmFormat: format, frameCapacity: AVAudioFrameCount(input.length)) else { throw SoundError.unreadable }
        try input.read(into: buffer)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let base = source.deletingPathExtension().lastPathComponent
        var name = base, n = 2
        while FileManager.default.fileExists(atPath: folder.appendingPathComponent(ownID(name)).path) { name = "\(base) \(n)"; n += 1 }
        let output = try AVAudioFile(forWriting: folder.appendingPathComponent(ownID(name)),
                                     settings: [AVFormatIDKey: kAudioFormatLinearPCM, AVSampleRateKey: format.sampleRate, AVNumberOfChannelsKey: format.channelCount, AVLinearPCMBitDepthKey: 16],
                                     commonFormat: format.commonFormat, interleaved: format.isInterleaved)
        try output.write(from: buffer)
        return ownID(name)
    }

    enum SoundError: LocalizedError {
        case tooLong, unreadable
        var errorDescription: String? { self == .tooLong ? "El sonido debe durar menos de 30 segundos." : "No se pudo leer el archivo de audio." }
    }
}
