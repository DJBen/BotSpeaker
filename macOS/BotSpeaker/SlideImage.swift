import Foundation
import ImageIO
import UniformTypeIdentifiers

enum SlideImage {
    enum EncodingError: LocalizedError {
        case unreadable, tooLarge
        var errorDescription: String? {
            switch self {
            case .unreadable: return "Cannot read the presentation image."
            case .tooLarge: return "Cannot fit the presentation image within Recall's size limit."
            }
        }
    }

    static func jpeg(from url: URL) throws -> Data {
        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: 1920
        ]
        guard let source = CGImageSourceCreateWithURL(url as CFURL, nil),
              let slide = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary)
        else { throw EncodingError.unreadable }
        for quality in [0.9, 0.75, 0.5] {
            let bytes = NSMutableData()
            guard let writer = CGImageDestinationCreateWithData(bytes, UTType.jpeg.identifier as CFString, 1, nil)
            else { break }
            CGImageDestinationAddImage(writer, slide, [kCGImageDestinationLossyCompressionQuality: quality] as CFDictionary)
            if CGImageDestinationFinalize(writer), bytes.length <= 1_376_256 {
                return bytes as Data
            }
        }
        throw EncodingError.tooLarge
    }
}
