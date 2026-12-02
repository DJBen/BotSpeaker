import Foundation

struct SlideDeck: Decodable, Identifiable {
    let id: String
    let name: String
    let prefix: String
    let titles: [String]
    func resource(_ slide: Int) -> String { "\(prefix)-\(slide)" }

    static let all: [SlideDeck] = {
        guard let url = Bundle.main.url(forResource: "recall-slide-decks", withExtension: "json"),
              let data = try? Data(contentsOf: url),
              let decks = try? JSONDecoder().decode([SlideDeck].self, from: data) else { return [] }
        return decks
    }()
}

struct MeetingSlide: Codable, Hashable {
    let preset: String
    let slide: Int

    func validate() throws {
        guard let deck = SlideDeck.all.first(where: { $0.id == preset }),
              slide > 0, slide <= deck.titles.count else {
            throw AppError("Choose a valid slide from a bundled preset.")
        }
    }
}
