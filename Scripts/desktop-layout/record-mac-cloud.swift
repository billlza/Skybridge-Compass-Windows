import Foundation
import Metal
import CryptoKit

struct Uniforms {
    var resolution: SIMD2<Float>
    var time: Float
    var quality: Float
    var intensity: Float
    var wind: Float
    var padding = SIMD2<Float>.zero
}
struct Scene: Encodable {
    let time: Float
    let quality: Float
    let meanRGB: [[Double]]
}
func required<T>(_ value: T?, _ failure: String) throws -> T {
    guard let value else {throw NSError(domain: "CloudReference", code: 1, userInfo: [NSLocalizedDescriptionKey: failure])}
    return value
}
// Usage: xcrun swift record-mac-cloud.swift <accepted signed app> <new capture directory>
guard CommandLine.arguments.count == 3 else { fatalError("Expected a signed Mac app and a new capture directory") }
let app = URL(fileURLWithPath: CommandLine.arguments[1])
let output = URL(fileURLWithPath: CommandLine.arguments[2])
let baselineURL = URL(fileURLWithPath: #filePath).deletingLastPathComponent().appendingPathComponent("signed-mac.json")
struct Layout: Decodable { struct Mac: Decodable { let CDHash: String }; let mac: Mac }
let baseline = try JSONDecoder().decode(Layout.self, from: Data(contentsOf: baselineURL))
func codesign(_ arguments: [String]) throws -> String {
    let tool = Process(), output = Pipe()
    tool.executableURL = URL(fileURLWithPath: "/usr/bin/codesign")
    tool.arguments = arguments + [app.path]
    tool.standardError = output
    try tool.run()
    let data = output.fileHandleForReading.readDataToEndOfFile()
    tool.waitUntilExit()
    guard tool.terminationStatus == 0 else { throw CocoaError(.fileReadCorruptFile) }
    return String(decoding: data, as: UTF8.self)
}
_ = try codesign(["--verify", "--deep", "--strict"])
let identity = try codesign(["-d", "--verbose=4"])
guard identity.split(separator: "\n").contains("CDHash=" + baseline.mac.CDHash) else {
    throw NSError(domain: "CloudReference", code: 2, userInfo: [NSLocalizedDescriptionKey: "Mac signature differs from signed-mac.json"])
}
guard !FileManager.default.fileExists(atPath: output.path) else { throw CocoaError(.fileWriteFileExists) }
let inputs = app.appendingPathComponent("Contents/Resources/SkyBridgeWeatherRendering_SkyBridgeWeatherRendering.bundle/Contents/Resources/ShaderAssets")
let width = 160, height = 96
let device = try required(MTLCreateSystemDefaultDevice(), "Metal device unavailable")
let queue = try required(device.makeCommandQueue(), "Metal queue unavailable")
let source = try String(contentsOf: inputs.appendingPathComponent("CloudVolume.metal"), encoding: .utf8)
let library = try device.makeLibrary(source: source, options: nil)
let pipeline = MTLRenderPipelineDescriptor()
pipeline.vertexFunction = try required(library.makeFunction(name: "cloudVertex"), "Missing cloud vertex")
pipeline.fragmentFunction = try required(library.makeFunction(name: "cloudFragment"), "Missing cloud fragment")
pipeline.colorAttachments[0].pixelFormat = .bgra8Unorm
let state = try device.makeRenderPipelineState(descriptor: pipeline)
let volume = try Data(contentsOf: inputs.appendingPathComponent("cloud_noise_volume.rgba"))
precondition(volume.count == 528 * 528 * 4 && MemoryLayout<Uniforms>.stride == 32)
let atlasDesc = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .rgba8Unorm, width: 528, height: 528, mipmapped: false)
atlasDesc.usage = [.shaderRead]
atlasDesc.storageMode = .shared
let atlas = try required(device.makeTexture(descriptor: atlasDesc), "Cannot create cloud volume")
volume.withUnsafeBytes { ptr in
    atlas.replace(region: MTLRegionMake2D(0, 0, 528, 528), mipmapLevel: 0, withBytes: ptr.baseAddress!, bytesPerRow: 528 * 4)
}
let desc = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .bgra8Unorm, width: width, height: height, mipmapped: false)
desc.usage = [.renderTarget]
desc.storageMode = .shared
let target = try required(device.makeTexture(descriptor: desc), "Missing capture texture")
let outputFolder = output
try FileManager.default.createDirectory(at: outputFolder, withIntermediateDirectories: true)
var frames: [Scene] = []
for (time, quality): (Float, Float) in [(0, 0.45), (4, 0.45), (4, 1)] {
    let buffer = try required(queue.makeCommandBuffer(), "No command buffer")
    let pass = MTLRenderPassDescriptor()
    pass.colorAttachments[0].texture = target
    pass.colorAttachments[0].loadAction = .clear
    pass.colorAttachments[0].storeAction = .store
    let encoder = try required(buffer.makeRenderCommandEncoder(descriptor: pass), "No render encoder")
    var uniforms = Uniforms(resolution: SIMD2(Float(width), Float(height)), time: time, quality: quality, intensity: 0.65, wind: 0.25)
    encoder.setRenderPipelineState(state)
    encoder.setFragmentTexture(atlas, index: 0)
    encoder.setFragmentBytes(&uniforms, length: MemoryLayout<Uniforms>.stride, index: 0)
    encoder.drawPrimitives(type: .triangle, vertexStart: 0, vertexCount: 3)
    encoder.endEncoding()
    buffer.commit()
    buffer.waitUntilCompleted()
    if let error = buffer.error {throw error}
    var bgra = [UInt8](repeating: 0, count: width*height*4)
    bgra.withUnsafeMutableBytes { ptr in
        target.getBytes(ptr.baseAddress!, bytesPerRow: width*4, from: MTLRegionMake2D(0,0,width,height), mipmapLevel: 0)
    }
    var means: [[Double]] = []
    for row in 0..<4 {
        for column in 0..<5 {
            let cx = (2*column+1)*width/10, cy = (2*row+1)*height/8
            var sum = [0,0,0]
            for y in (cy-2)...(cy+2) {
                for x in (cx-2)...(cx+2) {
                    let i=(y*width+x)*4
                    sum[0] += Int(bgra[i+2]); sum[1] += Int(bgra[i+1]); sum[2] += Int(bgra[i])
                }
            }
            means.append(sum.map { Double($0)/25 })
        }
    }
    try Data(bgra).write(to: outputFolder.appendingPathComponent("frame-"+String(frames.count)+".bgra"))
    frames.append(Scene(time: time, quality: quality, meanRGB: means))
}
struct Reference: Encodable {
    let signedMacCDHash: String
    let metalSHA256: String
    let atlasSHA256: String
    let width: Int
    let height: Int
    let intensity: Double
    let wind: Double
    let frames: [Scene]
}
func digest(_ data: Data) -> String {
    SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
}
let reference = Reference(signedMacCDHash: baseline.mac.CDHash, metalSHA256: digest(Data(source.utf8)),
                          atlasSHA256: digest(volume), width: width, height: height, intensity: 0.65, wind: 0.25, frames: frames)
let json = JSONEncoder()
json.outputFormatting = [.sortedKeys]
var encoded = try json.encode(reference)
encoded.append(10)
try encoded.write(to: output.appendingPathComponent("signed-mac-cloud-frames.json"))
print("Rendered three independent cloud frames on " + device.name)
