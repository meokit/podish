import SwiftUI
import UniformTypeIdentifiers

private struct AndroidDevicePreferences: Codable, Equatable {
    var version: Int
    var name: String
    var imagePath: String
    var memoryMiB: Int
    var orientation: String
    var fps: Int
}

private struct AndroidDevicePolicy: Codable {
    struct Size: Codable {
        let width: Int
        let height: Int
    }

    let memoryMiB: [Int]
    let orientations: [String: Size]
    let fps: [Int]
    let dpi: Int
}

private struct AndroidDeviceContract: Codable {
    let version: Int
    let defaults: AndroidDevicePreferences
    let browser: AndroidDevicePolicy

    static let current: Self = {
        // A build-time generated copy of the repo contract. Never user input.
        try! JSONDecoder().decode(Self.self, from: Data(androidDeviceContractJSON.utf8))
    }()
}

private struct AndroidDeviceDocument: FileDocument {
    static var readableContentTypes: [UTType] { [.json] }
    var data: Data

    init(data: Data) { self.data = data }
    init(configuration: ReadConfiguration) throws {
        guard let bytes = configuration.file.regularFileContents else {
            throw CocoaError(.fileReadCorruptFile)
        }
        data = bytes
    }
    func fileWrapper(configuration: WriteConfiguration) throws -> FileWrapper {
        FileWrapper(regularFileWithContents: data)
    }
}

/// Shared macOS/iOS layout prototype. Deliberately does not start or mutate
/// the existing Debian session. A native Android adapter is not yet connected.
struct AndroidDevicePreview: View {
    @Environment(\.dismiss) private var dismiss
    @AppStorage("podish.android.preview.v1") private var storedProfile = ""
    @State private var config = AndroidDeviceContract.current.defaults
    @State private var message = ""
    @State private var exportDocument: AndroidDeviceDocument?
    @State private var exporting = false

    private let contract = AndroidDeviceContract.current
    private let accent = Color(red: 0.74, green: 0.91, blue: 0.55)
    private let background = Color(red: 0.065, green: 0.086, blue: 0.11)
    private let surface = Color(red: 0.105, green: 0.14, blue: 0.17)
    private var policy: AndroidDevicePolicy { contract.browser }
    private var size: AndroidDevicePolicy.Size {
        policy.orientations[config.orientation] ?? policy.orientations["landscape"]!
    }

    private var valid: Bool {
        config.version == contract.version &&
        (1...60).contains(config.name.utf16.count) &&
        config.name == config.name.trimmingCharacters(in: .whitespacesAndNewlines) &&
        !config.name.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) &&
        config.imagePath.utf16.count <= 512 &&
        config.imagePath.range(of: #"\A/(?:[A-Za-z0-9_-][A-Za-z0-9_.-]*/)*image\.json\z"#,
                               options: .regularExpression) != nil &&
        policy.memoryMiB.contains(config.memoryMiB) &&
        policy.orientations[config.orientation] != nil && policy.fps.contains(config.fps)
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Image(systemName: "rectangle.inset.filled")
                    .foregroundStyle(accent)
                    .font(.system(size: 30))
                VStack(alignment: .leading, spacing: 2) {
                    Text("Podish Android").font(.title3.weight(.semibold))
                    Text("DEVICE LIBRARY PREVIEW").font(.caption2.weight(.semibold)).tracking(1.5)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                Button("Done") { dismiss() }.buttonStyle(.bordered)
            }
            .padding(20)
            Divider()
            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    Text("Plan a small Android device.")
                        .font(.largeTitle.weight(.semibold))
                        .fixedSize(horizontal: false, vertical: true)
                    Text("Android 13 · ARM64 · Shared device profile")
                        .foregroundStyle(.secondary)
                    ViewThatFits(in: .horizontal) {
                        HStack(alignment: .top, spacing: 16) {
                            displayCard.frame(minWidth: 280, idealWidth: 310)
                            settingsCard.frame(minWidth: 300, idealWidth: 340)
                        }
                        VStack(spacing: 16) {
                            settingsCard
                            displayCard
                        }
                    }
                    Text("Local profile only. Export JSON to the Browser device library or use podish android-run with a prepared native image. No Android guest data is stored here.")
                        .font(.footnote).foregroundStyle(.secondary)
                    if !message.isEmpty {
                        Text(message).font(.footnote).foregroundStyle(accent)
                    }
                }
                .padding(20)
                .frame(maxWidth: 900)
                .frame(maxWidth: .infinity)
            }
        }
        .background(background)
        .foregroundStyle(.white)
        .tint(accent)
        .preferredColorScheme(.dark)
        .onAppear {
            guard !storedProfile.isEmpty else { return }
            if let saved = try? JSONDecoder().decode(AndroidDevicePreferences.self, from: Data(storedProfile.utf8)) {
                config = saved
                if !valid {
                    config = contract.defaults
                    message = "Saved profile is invalid. Defaults shown; export or save explicitly to replace it."
                }
            } else {
                message = "Saved profile could not be read. Defaults shown."
            }
        }
        .fileExporter(isPresented: $exporting, document: exportDocument,
                      contentType: .json, defaultFilename: "podish-android-device.json") { result in
            switch result {
            case .success: message = "Shared profile exported."
            case .failure(let error): message = "Export failed: \(error.localizedDescription)"
            }
        }
    }

    private var displayCard: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text("Display").font(.headline)
                Spacer()
                Text("NOT CONNECTED").font(.caption2.weight(.semibold)).foregroundStyle(.orange)
            }
            ZStack {
                RoundedRectangle(cornerRadius: 12).fill(background)
                VStack(spacing: 8) {
                    Image(systemName: config.orientation == "portrait" ? "iphone" : "rectangle")
                        .foregroundStyle(accent).font(.system(size: 34))
                    Text("Display offline").font(.subheadline.weight(.medium))
                    Text("\(size.width) × \(size.height) · \(policy.dpi) dpi").font(.caption)
                        .foregroundStyle(.secondary)
                }
            }
            .aspectRatio(CGFloat(size.width) / CGFloat(size.height), contentMode: .fit)
            .frame(maxHeight: 240)
            Text("Android runtime adapter pending")
                .font(.headline)
            Text("The current Apple app runs Debian. This preview does not launch Android or change the existing session.")
                .font(.subheadline).foregroundStyle(.secondary)
            Divider()
            #if os(iOS)
            Text("Mobile capabilities").font(.subheadline.weight(.semibold))
            Text("Android image import, memory qualification, JIT entitlement, background execution and touch delivery are not yet validated.")
                .font(.footnote).foregroundStyle(.secondary)
            #else
            Text("Desktop capabilities").font(.subheadline.weight(.semibold))
            Text("Native CLI diagnostic is separate. Android presenter, touch, hardware graphics and APK install remain pending.")
                .font(.footnote).foregroundStyle(.secondary)
            #endif
        }
        .padding(17)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(surface, in: RoundedRectangle(cornerRadius: 16))
    }

    private var settingsCard: some View {
        VStack(alignment: .leading, spacing: 15) {
            Text("Device settings").font(.headline)
            Text("Device name").font(.caption.weight(.semibold))
            TextField("Name", text: $config.name).textFieldStyle(.roundedBorder)
            Text("Guest memory budget").font(.caption.weight(.semibold))
            Picker("Guest memory budget", selection: $config.memoryMiB) {
                ForEach(policy.memoryMiB, id: \.self) { value in
                    Text("\(Double(value) / 1024, specifier: "%g") GiB").tag(value)
                }
            }.labelsHidden().pickerStyle(.segmented)
            Text("Reference only; actual native budget will depend on host capabilities.")
                .font(.caption).foregroundStyle(.secondary)
            Text("Orientation").font(.caption.weight(.semibold))
            Picker("Orientation", selection: $config.orientation) {
                Text("Landscape").tag("landscape")
                Text("Portrait").tag("portrait")
            }.labelsHidden().pickerStyle(.segmented)
            DisclosureGroup("Advanced / portable source") {
                VStack(alignment: .leading, spacing: 10) {
                    Text("Browser image.json path").font(.caption)
                    TextField("/android/image.json", text: $config.imagePath).textFieldStyle(.roundedBorder)
                    Text("Native image selection is separate and not connected to this preview.")
                        .font(.caption).foregroundStyle(.secondary)
                    Picker("Requested FPS", selection: $config.fps) {
                        ForEach(policy.fps, id: \.self) { fps in Text("\(fps) fps").tag(fps) }
                    }
                }.padding(.top, 10)
            }.font(.subheadline)
            if !valid { Text("Check the profile name, image path and supported options.").font(.caption).foregroundStyle(.orange) }
            Button {
                guard let data = try? JSONEncoder().encode(config) else { return }
                storedProfile = String(decoding: data, as: UTF8.self)
                message = "Profile saved locally. Android is not running."
            } label: {
                Text("Save profile")
                    .font(.subheadline.weight(.semibold))
                    .frame(maxWidth: .infinity, minHeight: 44)
                    .foregroundStyle(background)
                    .background(accent.opacity(valid ? 1 : 0.4), in: RoundedRectangle(cornerRadius: 10))
            }.buttonStyle(.plain).disabled(!valid)
            Button {
                let encoder = JSONEncoder()
                encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
                guard let data = try? encoder.encode(config) else { return }
                exportDocument = AndroidDeviceDocument(data: data)
                exporting = true
            } label: {
                Label("Export JSON", systemImage: "square.and.arrow.up")
                    .frame(maxWidth: .infinity, minHeight: 26)
            }.buttonStyle(.bordered).disabled(!valid)
        }
        .padding(17)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(surface, in: RoundedRectangle(cornerRadius: 16))
    }
}
