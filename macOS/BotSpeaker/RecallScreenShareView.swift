import SwiftUI
import UniformTypeIdentifiers

/// Shares the controller with CLI/API requests; independent of speech preparation and playback.
struct RecallScreenShareView: View {
    struct Bot: Identifiable {
        let id: String
        let name: String
        let status: String
    }
    private static let thumbnails: [String: NSImage] = {
        var images: [String: NSImage] = [:]
        for deck in RecallController.slideDecks {
            for index in deck.titles.indices {
                let resource = deck.resource(index + 1)
                if let url = Bundle.main.url(forResource: resource, withExtension: "jpg") {
                    images[resource] = NSImage(contentsOf: url)
                }
            }
        }
        return images
    }()

    let model: AppModel
    let bots: [Bot]
    var selectedBot: String? = nil
    @State private var selection = ""
    @State private var preset = "harbor-cycle"
    @State private var slide = 1
    @State private var customImage: (name: String, jpeg: Data, preview: NSImage)?
    @State private var error: String?

    private var target: Bot? { bots.first { $0.id == (selectedBot ?? selection) } }
    private var state: String { target.flatMap { model.recall.screenShare($0.id)?["state"] as? String } ?? "" }
    private var busy: Bool { ["starting", "stopping"].contains(state) }

    var body: some View {
        GroupBox("Screen share") {
            VStack(alignment: .leading, spacing: 8) {
                if selectedBot == nil {
                    Picker("Presenting bot", selection: $selection) {
                        Text("Select a bot").tag("")
                        ForEach(bots) { bot in Text(bot.name).tag(bot.id) }
                    }
                } else if let target { Text("Presenting bot: \(target.name)") }
                HStack {
                    Button("Choose image…", action: chooseImage)
                    if let customImage {
                        Image(nsImage: customImage.preview).resizable().scaledToFit().frame(width: 80, height: 45)
                        Text(customImage.name).lineLimit(1).truncationMode(.middle)
                        Button("Use preset") { self.customImage = nil }
                    }
                }
                Picker("Slide preset", selection: $preset) {
                    ForEach(RecallController.slideDecks) { deck in Text(deck.name).tag(deck.id) }
                }
                .onChange(of: preset) { _, _ in slide = 1; customImage = nil }
                if let deck = RecallController.slideDecks.first(where: { $0.id == preset }) {
                    Text("Choose a slide").font(.headline)
                    LazyVGrid(columns: [GridItem(.adaptive(minimum: 128, maximum: 190), spacing: 10)], alignment: .leading, spacing: 10) {
                        ForEach(deck.titles.indices, id: \.self) { index in
                            slideButton(index + 1, deck: deck)
                        }
                    }
                }
                HStack {
                    Button(customImage == nil ? "Share slide \(slide)" : "Share image") {
                        request(customImage == nil ? "screenshare-start" : "screenshare-image")
                    }
                        .buttonStyle(.borderedProminent)
                        .disabled(!canShare || busy)
                    Button("Stop sharing") { request("screenshare-stop") }
                        .disabled(target == nil || busy || state == "stop_accepted")
                    if busy { ProgressView().controlSize(.small) }
                }
                if let hint {
                    Text(hint).font(.caption).foregroundStyle(.secondary)
                }
                if let message = error ?? target.flatMap({ model.recall.screenShare($0.id)?["error"] as? String }) {
                    Text(message).foregroundStyle(.red).font(.caption)
                }
            }.padding(4)
        }
        .onChange(of: bots.map(\.id), initial: true) { _, ids in
            if !ids.contains(selection) { selection = ids.first ?? "" }
        }
        .onChange(of: target?.id) { _, _ in error = nil }
    }

    private var canShare: Bool {
        ["in_call_recording", "in_call_not_recording"].contains(target?.status ?? "")
    }

    private var hint: String? {
        guard let target else { return "Choose a slide now. Select a bot in the meeting to share it." }
        if !canShare { return "You can choose a slide now. Sharing becomes available when \(target.name) is in the call." }
        switch state {
        case "starting": return "Sending slide to \(target.name)…"
        case "stopping": return "Stopping screen share…"
        case "stop_accepted": return "Stop request accepted."
        case "start_accepted":
            let next = model.recall.screenShare(target.id)?["hint"] as? String ?? "Check the meeting to confirm the slide is visible."
            return "Recall accepted the share request for \(target.name). \(next)"
        default: return nil
        }
    }

    private func slideButton(_ number: Int, deck: SlideDeck) -> some View {
        let title = deck.titles[number - 1]
        let selected = customImage == nil && number == slide
        return Button {
            customImage = nil
            slide = number
        } label: {
            VStack(alignment: .leading, spacing: 5) {
                Image(nsImage: Self.thumbnails[deck.resource(number)] ?? NSImage())
                    .resizable().aspectRatio(16.0 / 9, contentMode: .fit)
                    .clipShape(RoundedRectangle(cornerRadius: 4))
                    .overlay(alignment: .topTrailing) {
                        if selected {
                            Image(systemName: "checkmark.circle.fill")
                                .symbolRenderingMode(.palette)
                                .foregroundStyle(.white, Color.accentColor)
                                .padding(3)
                        }
                    }
                Text("\(number). \(title)").font(.caption).lineLimit(1)
            }
            .padding(5)
            .background(selected ? Color.accentColor.opacity(0.12) : .clear, in: RoundedRectangle(cornerRadius: 7))
            .overlay { RoundedRectangle(cornerRadius: 7).strokeBorder(selected ? Color.accentColor : Color.secondary.opacity(0.25), lineWidth: selected ? 2 : 1) }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .accessibilityLabel("Slide \(number), \(title)")
        .accessibilityAddTraits(selected ? .isSelected : [])
    }

    private func chooseImage() {
        let panel = NSOpenPanel()
        panel.allowedContentTypes = [.image]
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            let jpeg = try SlideImage.jpeg(from: url)
            guard let preview = NSImage(data: jpeg) else { throw SlideImage.EncodingError.unreadable }
            customImage = (url.lastPathComponent, jpeg, preview)
            error = nil
        } catch {
            self.error = error.localizedDescription
        }
    }

    private func request(_ action: String) {
        guard let target else { return }
        error = nil
        var body: [String: Any] = ["botId": target.id]
        if action == "screenshare-image", let customImage {
            body["jpeg"] = customImage.jpeg.base64EncodedString()
        } else if action == "screenshare-start" {
            body["preset"] = preset
            body["slide"] = slide
        }
        Task { @MainActor in
            do { _ = try await model.recall.handle(action, body, model: model) }
            catch { self.error = error.localizedDescription }
        }
    }
}
