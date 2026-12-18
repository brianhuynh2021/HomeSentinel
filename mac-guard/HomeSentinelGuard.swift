import AppKit
import AVFoundation
import CoreImage
import Darwin
import Foundation
import Vision

final class ZonePreviewView: NSView {
    let cameraLayer: AVCaptureVideoPreviewLayer
    private let zoneLayer = CAShapeLayer()
    var selected: GuardZone? { didSet { needsDisplay = true } }
    var onChange: ((GuardZone?) -> Void)?
    private var start: NSPoint?
    private var current: NSPoint?
    override var isFlipped: Bool { true }
    init(frame: NSRect, session: AVCaptureSession, selected: GuardZone?) {
        self.cameraLayer = AVCaptureVideoPreviewLayer(session: session)
        self.selected = selected
        super.init(frame: frame)
        wantsLayer = true
        cameraLayer.videoGravity = .resizeAspect
        cameraLayer.frame = bounds
        cameraLayer.autoresizingMask = [.layerWidthSizable, .layerHeightSizable]
        layer?.addSublayer(cameraLayer)
        zoneLayer.frame = bounds
        zoneLayer.autoresizingMask = [.layerWidthSizable, .layerHeightSizable]
        zoneLayer.fillColor = NSColor.systemTeal.withAlphaComponent(0.18).cgColor
        zoneLayer.strokeColor = NSColor.systemTeal.cgColor
        zoneLayer.lineWidth = 3
        layer?.addSublayer(zoneLayer)
    }
    required init?(coder: NSCoder) { fatalError("init(coder:) unsupported") }
    override func mouseDown(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        guard cameraLayer.layerRectConverted(fromMetadataOutputRect: CGRect(x: 0, y: 0, width: 1, height: 1)).contains(point) else { return }
        start = point; current = point; needsDisplay = true
    }
    override func mouseDragged(with event: NSEvent) { guard start != nil else { return }; current = convert(event.locationInWindow, from: nil); needsDisplay = true }
    override func mouseUp(with event: NSEvent) {
        guard let start else { return }
        let end = convert(event.locationInWindow, from: nil)
        let rect = NSRect(x: min(start.x,end.x), y: min(start.y,end.y), width: abs(end.x-start.x), height: abs(end.y-start.y)).intersection(cameraLayer.layerRectConverted(fromMetadataOutputRect: CGRect(x: 0, y: 0, width: 1, height: 1)))
        self.start = nil; current = nil
        if !rect.isNull, let zone = GuardZone.from(cameraLayer.metadataOutputRectConverted(fromLayerRect: rect)) { selected = zone; onChange?(zone) }
        needsDisplay = true
    }
    override func draw(_ dirtyRect: NSRect) {
        super.draw(dirtyRect)
        var outline: NSRect?
        if let start, let current { outline = NSRect(x: min(start.x,current.x), y: min(start.y,current.y), width: abs(current.x-start.x), height: abs(current.y-start.y)).intersection(cameraLayer.layerRectConverted(fromMetadataOutputRect: CGRect(x: 0, y: 0, width: 1, height: 1))) }
        else if let selected { outline = cameraLayer.layerRectConverted(fromMetadataOutputRect: selected.rect) }
        zoneLayer.path = outline.flatMap { $0.isNull ? nil : CGPath(rect: $0, transform: nil) }
    }
}

final class PreviewPhotoDelegate: NSObject, AVCapturePhotoCaptureDelegate {
    let completion: (Result<Data, Error>) -> Void
    init(completion: @escaping (Result<Data, Error>) -> Void) { self.completion = completion }
    private var result: Result<Data, Error>?
    func photoOutput(_ output: AVCapturePhotoOutput, didFinishProcessingPhoto photo: AVCapturePhoto, error: Error?) {
        if let error { result = .failure(error); return }
        guard let data = photo.fileDataRepresentation() else { result = .failure(GuardError("Không đọc được ảnh từ camera.")); return }
        result = .success(data)
    }
    func photoOutput(_ output: AVCapturePhotoOutput, didFinishCaptureFor resolvedSettings: AVCaptureResolvedPhotoSettings, error: Error?) {
        if let error { completion(.failure(error)) }
        else { completion(result ?? .failure(GuardError("Camera không trả ảnh."))) }
    }
}

final class HomeSentinelGuard: NSObject, NSApplicationDelegate, NSWindowDelegate, AVCaptureVideoDataOutputSampleBufferDelegate, @unchecked Sendable {
    private let stateLock = NSLock()
    private let captureQueue = DispatchQueue(label: "homesentinel.guard.capture")
    private let imageContext = CIContext()
    private var session: AVCaptureSession?
    private var previewWindow: NSWindow?
    private var previewSession: AVCaptureSession?
    private var previewPhotoOutput: AVCapturePhotoOutput?
    private var previewPhotoDelegate: PreviewPhotoDelegate?
    private var previewTestButton: NSButton?
    private var previewTestStatus: NSTextField?
    private var previewTestBusy = false
    private let previewQueue = DispatchQueue(label: "homesentinel.guard.preview")
    private var previewGeneration = 0
    private var previewButton: NSButton!
    private var zoneLabel: NSTextField!
    private var zonePreview: ZonePreviewView?
    private var zone: GuardZone?
    private var lastZoneAlert = Date.distantPast
    private var activeOutput: AVCaptureVideoDataOutput?
    private var stateVersion = 0
    private var mailStatus = GuardMailStatus()
    private var mailSequence = 0
    private var statusItem: NSStatusItem!
    private var window: NSWindow!
    private var statusLabel: NSTextField!
    private var statusDetailLabel: NSTextField!
    private var statusCard: NSView!
    private var statusIcon: NSImageView!
    private var startTimePicker: NSDatePicker!
    private var endTimePicker: NSDatePicker!
    private var scheduleButton: NSButton!
    private var scheduleNoteLabel: NSTextField!
    private var startButton: NSButton!
    private var stopButton: NSButton!
    private var silenceButton: NSButton!
    private var startItem: NSMenuItem!
    private var stopItem: NSMenuItem!
    private var silenceItem: NSMenuItem!
    private var scheduleItem: NSMenuItem!
    private var stateItem: NSMenuItem!
    private var currentState = "Chưa bật canh phòng"
    private var healthTimer: Timer?
    private var alarmTimer: Timer?
    private var alarmSound: NSSound?
    private var alarmReason: String?
    private var personAlarmStarted = Date.distantPast
    private var keepAwake: Process?
    private var armSignal: DispatchSourceSignal?
    private var isStarting = false
    private var isArmed = false
    private var lockQueued = false
    private var startedAt = Date.distantPast
    private var captureStartedAt = Date.distantFuture
    private var lastSampleAt = Date.distantPast
    private var lastFrameAt = Date.distantPast
    private var lastPersonPhotoAt = Date.distantPast
    private var lastPersonSeenAt = Date.distantPast
    private var lastPersonMovementAt = Date.distantPast
    private var personAlerted = false
    private var previousGray: [UInt8]?
    private var lastJPEG: Data?
    private var saveOption: NSButton!
    private var mailOption: NSButton!
    private var photosButton: NSButton!
    private var linkButton: NSButton!
    private let link = GuardLink()
    private let album = GuardMailStore.directory.appendingPathComponent("Photos", isDirectory: true)
    private let archiveQueue = DispatchQueue(label: "guard.photos", qos: .utility)
    private var archive: GuardArchive?
    private var archiveFailure = false
    private var lastRemoteShot = Date.distantPast
    private var scheduleEnabled = false
    private var schedulePending = false
    private var scheduleStart = 23 * 60
    private var scheduleEnd = 5 * 60

    func applicationDidFinishLaunching(_ notification: Notification) {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let iconURL = Bundle.main.url(forResource: "HomeSentinel", withExtension: "icns"), let icon = NSImage(contentsOf: iconURL) {
            icon.size = NSSize(width: 19, height: 19)
            statusItem.button?.image = icon
            statusItem.button?.imagePosition = .imageOnly
        } else {
            statusItem.button?.title = "⌁"
        }
        let menu = NSMenu()
        stateItem = NSMenuItem(title: "Chưa bật canh phòng", action: nil, keyEquivalent: "")
        stateItem.isEnabled = false
        menu.addItem(stateItem)
        menu.addItem(.separator())
        let showItem = NSMenuItem(title: "Mở cửa sổ HomeSentinel", action: #selector(showWindow), keyEquivalent: "")
        showItem.target = self
        menu.addItem(showItem)
        let mailItem = NSMenuItem(title: "Cấu hình Gmail", action: #selector(configureMail), keyEquivalent: "")
        mailItem.target = self
        menu.addItem(mailItem)
        let testItem = NSMenuItem(title: "Gửi email thử", action: #selector(testMail), keyEquivalent: "")
        testItem.target = self
        menu.addItem(testItem)
        startItem = NSMenuItem(title: "Bật canh phòng và khóa Mac", action: #selector(startGuard), keyEquivalent: "")
        startItem.target = self
        menu.addItem(startItem)
        stopItem = NSMenuItem(title: "Dừng canh phòng", action: #selector(stopGuard), keyEquivalent: "")
        stopItem.target = self
        stopItem.isEnabled = false
        menu.addItem(stopItem)
        silenceItem = NSMenuItem(title: "Tắt còi", action: #selector(silenceAlarm), keyEquivalent: "")
        silenceItem.target = self
        silenceItem.isEnabled = false
        menu.addItem(silenceItem)
        scheduleItem = NSMenuItem(title: "Tắt lịch canh phòng", action: #selector(turnOffSchedule), keyEquivalent: "")
        scheduleItem.target = self
        scheduleItem.isEnabled = false
        menu.addItem(scheduleItem)
        menu.addItem(.separator())
        let quit = NSMenuItem(title: "Thoát", action: #selector(quitGuard), keyEquivalent: "q")
        quit.target = self
        menu.addItem(quit)
        statusItem.menu = menu
        if let data = UserDefaults.standard.data(forKey: "guardWindowZone"), let saved = try? JSONDecoder().decode(GuardZone.self, from: data), saved.valid { zone = saved }
        makeWindow()
        signal(SIGUSR1, SIG_IGN)
        let source = DispatchSource.makeSignalSource(signal: SIGUSR1, queue: .main)
        source.setEventHandler { [weak self] in self?.startGuard() }
        source.resume()
        armSignal = source
        healthTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in self?.checkCamera() }
        setState("Chưa bật canh phòng")
        cleanAlbum()
        Timer.scheduledTimer(withTimeInterval: 300, repeats: true) { [weak self] _ in self?.cleanAlbum() }
        DispatchQueue.global(qos: .utility).async { GuardMailStore.importBootstrapIfPresent() }
    }

    private func prepareAlerts() throws {
        if saveOption.state == .on && archive == nil {
            do { archive = try GuardArchive.open(directory: album) }
            catch { throw GuardError("Không mở được kho ảnh. Kiểm tra Keychain hoặc bỏ chọn lưu ảnh.") }
        }
        if mailOption.state == .on {
            guard GuardMailStore.ready() || editMailSettings() else { throw GuardError("Hãy cài Gmail hoặc bỏ chọn gửi Gmail.") }
            try GuardMailStore.verifyPassword()
        }
        archiveFailure = false
    }

    @objc private func optionsChanged() {
        UserDefaults.standard.set(mailOption.state == .on, forKey: "sendMail")
        UserDefaults.standard.set(saveOption.state == .on, forKey: "localPhotos")
        if saveOption.state == .off { archive = nil; archiveFailure = false }
        refreshWindowState()
    }

    private func cleanAlbum() {
        let path = album
        archiveQueue.async {
            do { _ = try GuardArchive.prune(path) }
            catch { DispatchQueue.main.async { self.archiveFailure = true; self.refreshWindowState() } }
        }
    }

    private func savePhoto(_ data: Data?, reason: String) {
        guard saveOption.state == .on, let archive, let data else { return }
        archiveQueue.async {
            do { try archive.save(data, reason: reason) }
            catch { DispatchQueue.main.async { self.archiveFailure = true; self.refreshWindowState() } }
        }
    }

    @objc private func showAlbum() {
        do {
            let urls = try archiveQueue.sync { try GuardArchive.prune(album) }
            guard !urls.isEmpty else { setState("Chưa có ảnh trong 24 giờ qua"); return }
            let reader = try archive ?? GuardArchive.open(directory: album)
            let reasons = ["person":"Phát hiện người", "camera_lost":"Mất webcam", "window_motion":"Chuyển động trong vùng", "pulse":"Tín hiệu từ điện thoại"]
            for (index, url) in urls.enumerated() {
                let alert = NSAlert()
                if let entry = try? reader.read(url), let image = NSImage(data: entry.jpeg) {
                    let view = NSImageView(frame: NSRect(x: 0, y: 0, width: 420, height: 280))
                    view.imageScaling = .scaleProportionallyUpOrDown
                    view.image = image
                    alert.accessoryView = view
                    alert.informativeText = (reasons[entry.reason] ?? "Sự kiện") + " · " + DateFormatter.localizedString(from: entry.time, dateStyle: .short, timeStyle: .medium)
                } else { alert.informativeText = "Ảnh đã hết hạn hoặc không thể giải mã." }
                alert.messageText = "Ảnh trên Mac · \(index + 1)/\(urls.count)"
                alert.addButton(withTitle: "Đóng")
                alert.addButton(withTitle: "Ảnh tiếp")
                alert.buttons[1].isEnabled = index + 1 < urls.count
                alert.addButton(withTitle: "Xóa ảnh")
                let result = alert.runModal()
                if result == .alertFirstButtonReturn { break }
                if result == .alertThirdButtonReturn {
                    let confirm = NSAlert()
                    confirm.messageText = "Xóa vĩnh viễn ảnh này?"
                    confirm.addButton(withTitle: "Hủy")
                    confirm.addButton(withTitle: "Xóa")
                    if confirm.runModal() == .alertSecondButtonReturn {
                        try archiveQueue.sync { try FileManager.default.removeItem(at: url) }
                    }
                }
            }
        } catch { setState("Không mở được kho ảnh trên Mac") }
    }

    @objc private func pairLaptop() {
        if link.paired { link.unlink(); return }
        let alert = NSAlert()
        alert.messageText = "Ghép với máy chủ trên Mac"
        alert.informativeText = "Mở localhost:8080 trên Mac, vào Thiết bị → Nhóm camera và cảm biến và tạo mã Mac. Chỉ trao đổi tín hiệu, không gửi ảnh. Phiên tối đa 12 giờ."
        let code = NSSecureTextField(frame: NSRect(x: 0, y: 0, width: 310, height: 26))
        code.placeholderString = "Dán mã dùng một lần"
        alert.accessoryView = code
        alert.window.initialFirstResponder = code
        alert.addButton(withTitle: "Ghép")
        alert.addButton(withTitle: "Hủy")
        if alert.runModal() == .alertFirstButtonReturn {
            link.pair(code.stringValue.trimmingCharacters(in: .whitespacesAndNewlines))
        }
    }

    private func makeWindow() {
        window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 620, height: 608), styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
        window.title = "HomeSentinel Guard"
        window.appearance = NSAppearance(named: .darkAqua)
        window.center()
        let canvas = NSView(frame: NSRect(x: 0, y: 0, width: 620, height: 608))
        canvas.wantsLayer = true
        canvas.layer?.backgroundColor = NSColor(srgbRed: 0.055, green: 0.08, blue: 0.13, alpha: 1).cgColor
        window.contentView = canvas

        func label(_ text: String, frame: NSRect, size: CGFloat, weight: NSFont.Weight = .regular, color: NSColor = .white) {
            let field = NSTextField(labelWithString: text)
            field.frame = frame
            field.font = .systemFont(ofSize: size, weight: weight)
            field.textColor = color
            canvas.addSubview(field)
        }
        let muted = NSColor(srgbRed: 0.64, green: 0.71, blue: 0.79, alpha: 1)
        let accent = NSColor(srgbRed: 0.36, green: 0.82, blue: 0.9, alpha: 1)
        if let iconURL = Bundle.main.url(forResource: "HomeSentinel", withExtension: "icns"), let icon = NSImage(contentsOf: iconURL) {
            let logo = NSImageView(frame: NSRect(x: 526, y: 502, width: 60, height: 60))
            logo.image = icon
            logo.imageScaling = .scaleProportionallyUpOrDown
            canvas.addSubview(logo)
        }
        label("HOMESENTINEL  /  MAC GUARD", frame: NSRect(x: 32, y: 556, width: 500, height: 18), size: 11, weight: .bold, color: accent)
        let soundButton = NSButton(title: "Thử còi", target: self, action: #selector(testSound))
        soundButton.frame = NSRect(x: 248, y: 547, width: 82, height: 29)
        soundButton.bezelStyle = .rounded
        canvas.addSubview(soundButton)
        let testButton = NSButton(title: "Gửi thử", target: self, action: #selector(testMail))
        testButton.frame = NSRect(x: 336, y: 547, width: 78, height: 29)
        testButton.isBordered = false
        testButton.attributedTitle = NSAttributedString(string: "Gửi thử", attributes: [.foregroundColor: accent, .font: NSFont.systemFont(ofSize: 12, weight: .semibold)])
        canvas.addSubview(testButton)
        let mailButton = NSButton(title: "Cài Gmail", target: self, action: #selector(configureMail))
        mailButton.frame = NSRect(x: 420, y: 547, width: 99, height: 29)
        mailButton.isBordered = false
        mailButton.attributedTitle = NSAttributedString(string: "Cài Gmail", attributes: [.foregroundColor: accent, .font: NSFont.systemFont(ofSize: 12, weight: .semibold)])
        canvas.addSubview(mailButton)
        label("Canh phòng tại nhà", frame: NSRect(x: 32, y: 507, width: 556, height: 40), size: 30, weight: .bold)
        label("Giữ nắp mở và cắm sạc. Webcam và còi hoạt động cả khi mất mạng.", frame: NSRect(x: 32, y: 478, width: 556, height: 22), size: 14, color: muted)

        saveOption = NSButton(checkboxWithTitle: "Lưu ảnh 24 giờ", target: self, action: #selector(optionsChanged))
        saveOption.state = UserDefaults.standard.bool(forKey: "localPhotos") ? .on : .off
        saveOption.toolTip = "Mã hóa tối đa 20 ảnh sự kiện trên Mac"
        mailOption = NSButton(checkboxWithTitle: "Gửi Gmail", target: self, action: #selector(optionsChanged))
        let mailEnabled = UserDefaults.standard.object(forKey: "sendMail") as? Bool ?? GuardMailStore.ready()
        mailOption.state = mailEnabled ? .on : .off
        photosButton = NSButton(title: "Xem ảnh", target: self, action: #selector(showAlbum))
        linkButton = NSButton(title: "Ghép Wi-Fi", target: self, action: #selector(pairLaptop))
        link.status = { [weak self] text in
            self?.linkButton.title = text
            self?.linkButton.toolTip = self?.link.paired == true ? "Bấm để ngắt ghép trên Mac" : "Ghép máy chủ tại nhà"
        }
        for (button, x, width) in [(saveOption!,32,142),(mailOption!,180,114),(photosButton!,300,114),(linkButton!,420,168)] {
            button.frame = NSRect(x: x, y: 429, width: width, height: 32)
            canvas.addSubview(button)
        }

        statusCard = NSView(frame: NSRect(x: 32, y: 306, width: 556, height: 103))
        statusCard.wantsLayer = true
        statusCard.layer?.cornerRadius = 16
        statusCard.layer?.backgroundColor = NSColor(srgbRed: 0.09, green: 0.14, blue: 0.21, alpha: 1).cgColor
        statusCard.layer?.borderWidth = 1
        canvas.addSubview(statusCard)
        let iconBackground = NSView(frame: NSRect(x: 20, y: 29, width: 44, height: 44))
        iconBackground.wantsLayer = true
        iconBackground.layer?.cornerRadius = 12
        iconBackground.layer?.backgroundColor = NSColor(srgbRed: 0.13, green: 0.25, blue: 0.31, alpha: 1).cgColor
        statusCard.addSubview(iconBackground)
        statusIcon = NSImageView(frame: NSRect(x: 10, y: 10, width: 24, height: 24))
        statusIcon.image = NSImage(systemSymbolName: "shield.fill", accessibilityDescription: "Trạng thái canh phòng")
        statusIcon.contentTintColor = accent
        iconBackground.addSubview(statusIcon)
        statusLabel = NSTextField(wrappingLabelWithString: currentState)
        statusLabel.frame = NSRect(x: 78, y: 58, width: 455, height: 24)
        statusLabel.font = .systemFont(ofSize: 17, weight: .semibold)
        statusLabel.textColor = .white
        statusCard.addSubview(statusLabel)
        statusDetailLabel = NSTextField(wrappingLabelWithString: "Sẵn sàng. Bật để mở webcam và khóa màn hình.")
        statusDetailLabel.frame = NSRect(x: 78, y: 19, width: 455, height: 35)
        statusDetailLabel.font = .systemFont(ofSize: 12)
        statusDetailLabel.textColor = muted
        statusCard.addSubview(statusDetailLabel)

        label("XEM TRƯỚC WEBCAM", frame: NSRect(x: 32, y: 275, width: 280, height: 17), size: 11, weight: .bold, color: muted)
        zoneLabel = NSTextField(labelWithString: "")
        zoneLabel.frame = NSRect(x: 32, y: 244, width: 370, height: 22)
        zoneLabel.font = .systemFont(ofSize: 12); zoneLabel.textColor = muted
        canvas.addSubview(zoneLabel)
        updateZoneLabel()
        previewButton = NSButton(title: "Xem camera", target: self, action: #selector(showPreview))
        previewButton.frame = NSRect(x: 420, y: 240, width: 168, height: 31)
        previewButton.bezelStyle = .rounded
        canvas.addSubview(previewButton)

        let scheduleCard = NSView(frame: NSRect(x: 32, y: 116, width: 556, height: 113))
        scheduleCard.wantsLayer = true
        scheduleCard.layer?.cornerRadius = 13
        scheduleCard.layer?.backgroundColor = NSColor(srgbRed: 0.09, green: 0.14, blue: 0.21, alpha: 1).cgColor
        scheduleCard.layer?.borderWidth = 1
        scheduleCard.layer?.borderColor = NSColor(srgbRed: 0.2, green: 0.31, blue: 0.38, alpha: 1).cgColor
        canvas.addSubview(scheduleCard)
        func scheduleLabel(_ text: String, x: CGFloat, y: CGFloat, width: CGFloat, size: CGFloat, color: NSColor) {
            let field = NSTextField(labelWithString: text)
            field.frame = NSRect(x: x, y: y, width: width, height: 18)
            field.font = .systemFont(ofSize: size, weight: size <= 10 ? .bold : .regular)
            field.textColor = color
            scheduleCard.addSubview(field)
        }
        scheduleLabel("HẸN GIỜ CANH PHÒNG", x: 17, y: 84, width: 235, size: 11, color: accent)
        scheduleLabel("TỪ", x: 17, y: 61, width: 80, size: 10, color: muted)
        scheduleLabel("ĐẾN", x: 186, y: 61, width: 80, size: 10, color: muted)
        for (hour, minute, x) in [(23, 0, 17), (5, 0, 186)] {
            let picker = NSDatePicker(frame: NSRect(x: x, y: 34, width: 143, height: 28))
            picker.datePickerStyle = .textFieldAndStepper
            picker.datePickerElements = .hourMinute
            picker.dateValue = Calendar.current.date(bySettingHour: hour, minute: minute, second: 0, of: Date()) ?? Date()
            picker.font = .systemFont(ofSize: 13)
            scheduleCard.addSubview(picker)
            if x == 17 { startTimePicker = picker } else { endTimePicker = picker }
        }
        scheduleButton = NSButton(title: "Bật lịch", target: self, action: #selector(toggleSchedule))
        scheduleButton.frame = NSRect(x: 402, y: 37, width: 136, height: 37)
        scheduleButton.isBordered = false
        scheduleButton.wantsLayer = true
        scheduleButton.layer?.cornerRadius = 9
        scheduleCard.addSubview(scheduleButton)
        scheduleNoteLabel = NSTextField(labelWithString: "Ứng dụng phải tiếp tục chạy và Mac phải còn nguồn.")
        scheduleNoteLabel.frame = NSRect(x: 17, y: 8, width: 520, height: 18)
        scheduleNoteLabel.font = .systemFont(ofSize: 11)
        scheduleNoteLabel.textColor = muted
        scheduleCard.addSubview(scheduleNoteLabel)

        func actionButton(_ title: String, color: NSColor, action: Selector) -> NSButton {
            let button = NSButton(title: title, target: self, action: action)
            button.isBordered = false
            button.wantsLayer = true
            button.layer?.cornerRadius = 12
            button.layer?.backgroundColor = color.cgColor
            button.font = .systemFont(ofSize: 15, weight: .semibold)
            button.contentTintColor = .white
            button.attributedTitle = NSAttributedString(string: title, attributes: [.foregroundColor: NSColor.white, .font: NSFont.systemFont(ofSize: 15, weight: .semibold)])
            canvas.addSubview(button)
            return button
        }
        startButton = actionButton("Bật canh phòng và khóa Mac", color: NSColor(srgbRed: 0.12, green: 0.55, blue: 0.7, alpha: 1), action: #selector(startGuard))
        startButton.frame = NSRect(x: 32, y: 47, width: 556, height: 51)
        stopButton = actionButton("Dừng canh phòng", color: NSColor(srgbRed: 0.65, green: 0.22, blue: 0.25, alpha: 1), action: #selector(stopGuard))
        stopButton.frame = startButton.frame
        stopButton.isEnabled = false
        stopButton.isHidden = true
        silenceButton = actionButton("Tắt còi", color: NSColor(srgbRed: 0.2, green: 0.29, blue: 0.38, alpha: 1), action: #selector(silenceAlarm))
        silenceButton.frame = NSRect(x: 420, y: 47, width: 168, height: 51)
        silenceButton.isEnabled = false
        silenceButton.isHidden = true
        label("Khi trở về: mở khóa Mac, rồi bấm Dừng canh phòng.", frame: NSRect(x: 32, y: 17, width: 556, height: 17), size: 11, color: muted)
        refreshScheduleUI()
        refreshWindowState()
        window.makeKeyAndOrderFront(nil)
        NSApplication.shared.activate(ignoringOtherApps: true)
    }

    private func refreshWindowState() {
        guard window != nil else { return }
        stateLock.lock()
        let armed = isArmed, starting = isStarting
        stateLock.unlock()
        let alarming = alarmTimer != nil
        let showStop = armed || alarming
        previewButton.isEnabled = !armed && !starting && !scheduleEnabled && !schedulePending && !alarming
        for button in [saveOption, mailOption, photosButton, linkButton] { button?.isEnabled = previewButton.isEnabled }
        startButton.isHidden = showStop
        stopButton.isHidden = !showStop
        stopButton.frame = NSRect(x: 32, y: 47, width: alarming ? 378 : 556, height: 51)
        silenceButton.isHidden = !alarming
        statusDetailLabel.stringValue = alarming ? "Còi đang kêu. Dừng để tắt camera và còi." : armed ? "Webcam vẫn theo dõi sau khi màn hình khóa." : starting ? "Đang mở webcam…" : scheduleEnabled ? "Lịch đang bật; Mac sẽ tự khóa khi đến giờ bắt đầu." : "Sẵn sàng. Bật để mở webcam và khóa màn hình."
        if mailOption.state == .on && mailStatus.failure != nil { statusDetailLabel.stringValue = "Gửi email thất bại. Kiểm tra mạng và Cài Gmail." }
        if archiveFailure { statusDetailLabel.stringValue = "Có lỗi lưu hoặc dọn ảnh trên Mac. Kiểm tra ổ đĩa." }
        statusIcon.image = NSImage(systemSymbolName: alarming ? "exclamationmark.shield.fill" : armed ? "checkmark.shield.fill" : "shield.fill", accessibilityDescription: "Trạng thái canh phòng")
        statusIcon.contentTintColor = alarming ? .systemOrange : armed ? .systemGreen : NSColor(srgbRed: 0.36, green: 0.82, blue: 0.9, alpha: 1)
        statusCard.layer?.borderColor = (alarming ? NSColor.systemOrange : armed ? NSColor.systemGreen : NSColor(srgbRed: 0.22, green: 0.35, blue: 0.43, alpha: 1)).withAlphaComponent(0.45).cgColor
    }

    private func minutes(_ date: Date) -> Int {
        let parts = Calendar.current.dateComponents([.hour, .minute], from: date)
        return (parts.hour ?? 0) * 60 + (parts.minute ?? 0)
    }

    private func scheduleText() -> String {
        String(format: "%02d:%02d–%02d:%02d", scheduleStart / 60, scheduleStart % 60, scheduleEnd / 60, scheduleEnd % 60)
    }

    private func refreshScheduleUI() {
        guard scheduleButton != nil else { return }
        let title = schedulePending ? "Đang kiểm tra…" : scheduleEnabled ? "Tắt lịch" : "Bật lịch"
        scheduleButton.attributedTitle = NSAttributedString(string: title, attributes: [.foregroundColor: NSColor.white, .font: NSFont.systemFont(ofSize: 13, weight: .semibold)])
        scheduleButton.layer?.backgroundColor = (scheduleEnabled ? NSColor(srgbRed: 0.57, green: 0.25, blue: 0.24, alpha: 1) : NSColor(srgbRed: 0.12, green: 0.49, blue: 0.58, alpha: 1)).cgColor
        scheduleButton.isEnabled = !schedulePending
        startTimePicker.isEnabled = !scheduleEnabled && !schedulePending
        endTimePicker.isEnabled = !scheduleEnabled && !schedulePending
        scheduleItem?.isEnabled = scheduleEnabled
        refreshWindowState()
    }

    private func ensureKeepAwake() throws {
        if keepAwake?.isRunning == true { return }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/caffeinate")
        process.arguments = ["-i", "-w", String(ProcessInfo.processInfo.processIdentifier)]
        try process.run()
        keepAwake = process
    }

    @objc private func toggleSchedule() {
        closePreview()
        if scheduleEnabled { turnOffSchedule(); return }
        guard !schedulePending else { return }
        let start = minutes(startTimePicker.dateValue), end = minutes(endTimePicker.dateValue)
        guard start != end else { scheduleNoteLabel.stringValue = "Giờ bắt đầu và kết thúc phải khác nhau."; return }
        do { try prepareAlerts() }
        catch { scheduleNoteLabel.stringValue = error.localizedDescription; return }
        schedulePending = true
        scheduleNoteLabel.stringValue = "Đang kiểm tra quyền webcam…"
        refreshScheduleUI()
        Task {
            do {
                let allowed = await withCheckedContinuation { continuation in
                    AVCaptureDevice.requestAccess(for: .video) { continuation.resume(returning: $0) }
                }
                guard allowed else { throw GuardError("Chưa có quyền camera cho ứng dụng.") }
                DispatchQueue.main.async {
                    guard self.schedulePending else { return }
                    do {
                        try self.ensureKeepAwake()
                        self.scheduleStart = start; self.scheduleEnd = end
                        self.scheduleEnabled = true; self.schedulePending = false
                        self.scheduleNoteLabel.stringValue = "Lịch \(self.scheduleText()) · giữ Mac mở nắp và còn nguồn."
                        self.refreshScheduleUI()
                        self.checkSchedule()
                    } catch {
                        self.schedulePending = false
                        self.scheduleNoteLabel.stringValue = "Không giữ được Mac thức: \(error.localizedDescription)"
                        self.refreshScheduleUI()
                    }
                }
            } catch {
                DispatchQueue.main.async {
                    self.schedulePending = false
                    self.scheduleNoteLabel.stringValue = error.localizedDescription
                    self.refreshScheduleUI()
                }
            }
        }
    }

    @objc private func turnOffSchedule() {
        schedulePending = false; scheduleEnabled = false
        refreshScheduleUI()
        stateLock.lock(); let active = isStarting || isArmed; stateLock.unlock()
        if active {
            stopCapture(); silenceAlarm(); setState("Đã tắt lịch và dừng canh phòng")
        } else {
            keepAwake?.terminate(); keepAwake = nil
            scheduleNoteLabel.stringValue = "Ứng dụng phải tiếp tục chạy và Mac phải còn nguồn."
            setState("Đã tắt lịch canh phòng")
        }
    }

    private func checkSchedule() {
        guard scheduleEnabled else { return }
        let now = minutes(Date())
        stateLock.lock(); let active = isStarting || isArmed; stateLock.unlock()
        if !GuardSchedule.contains(now, start: scheduleStart, end: scheduleEnd) {
            if active {
                stopCapture(keepAwakeForSchedule: true)
                silenceAlarm()
                setState("Ngoài khung giờ; đã dừng canh phòng")
            } else if !currentState.hasPrefix("Đang chờ lịch") {
                setState("Đang chờ lịch \(scheduleText())")
            }
            return
        }
        if !active && alarmTimer == nil { beginGuard(scheduled: true) }
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showWindow()
        return true
    }

    @objc private func showWindow() {
        window.makeKeyAndOrderFront(nil)
        NSApplication.shared.activate(ignoringOtherApps: true)
    }

    func applicationWillTerminate(_ notification: Notification) {
        closePreview(); stopCapture(); silenceAlarm()
    }

    @objc private func showPreview() {
        stateLock.lock(); let busy = isArmed || isStarting; stateLock.unlock()
        guard !busy && !scheduleEnabled && !schedulePending && alarmTimer == nil else { return }
        if let previewWindow { previewWindow.makeKeyAndOrderFront(nil); return }
        previewGeneration += 1
        let generation = previewGeneration
        previewButton.isEnabled = false
        AVCaptureDevice.requestAccess(for: .video) { [weak self] allowed in
            DispatchQueue.main.async {
                guard let self, self.previewGeneration == generation else { return }
                self.refreshWindowState()
                guard allowed else { self.setState("Hãy cấp quyền camera cho ứng dụng trong Cài đặt macOS."); return }
                do { try self.openPreview() }
                catch { self.setState("Không mở được camera xem trước: \(error.localizedDescription)") }
            }
        }
    }

    private func openPreview() throws {
        guard let device = AVCaptureDevice.default(for: .video) else { throw GuardError("Không tìm thấy webcam.") }
        let input = try AVCaptureDeviceInput(device: device)
        let capture = AVCaptureSession()
        capture.sessionPreset = .medium
        guard capture.canAddInput(input) else { throw GuardError("Không thể mở webcam.") }
        capture.addInput(input)
        let photoOutput = AVCapturePhotoOutput()
        guard capture.canAddOutput(photoOutput) else { throw GuardError("Camera không hỗ trợ chụp ảnh thử.") }
        capture.addOutput(photoOutput)
        previewPhotoOutput = photoOutput
        let preview = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 640, height: 440), styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
        preview.title = "Xem trước camera"
        preview.isReleasedWhenClosed = false
        preview.delegate = self
        preview.appearance = NSAppearance(named: .darkAqua)
        let view = ZonePreviewView(frame: NSRect(x: 16, y: 100, width: 608, height: 324), session: capture, selected: zone)
        if let connection = view.cameraLayer.connection, connection.isVideoMirroringSupported { connection.automaticallyAdjustsVideoMirroring = false; connection.isVideoMirrored = false }
        view.onChange = { [weak self] zone in self?.saveZone(zone) }
        preview.contentView?.addSubview(view)
        zonePreview = view
        let title = NSTextField(labelWithString: "Kéo chuột để khoanh vùng cửa sổ trên hình")
        title.frame = NSRect(x: 20, y: 68, width: 480, height: 20)
        title.font = .systemFont(ofSize: 13, weight: .semibold)
        preview.contentView?.addSubview(title)
        let note = NSTextField(labelWithString: "Chuyển động trong vùng có thể gửi email; cây rung và ánh sáng cũng có thể báo.")
        note.frame = NSRect(x: 20, y: 43, width: 600, height: 18)
        note.font = .systemFont(ofSize: 11); note.textColor = .secondaryLabelColor
        preview.contentView?.addSubview(note)
        let status = NSTextField(labelWithString: "")
        status.frame = NSRect(x: 192, y: 13, width: 300, height: 18)
        status.font = .systemFont(ofSize: 11); status.textColor = .secondaryLabelColor
        preview.contentView?.addSubview(status); previewTestStatus = status
        let testPhoto = NSButton(title: "Chụp và gửi ảnh thử", target: self, action: #selector(sendPreviewPhoto))
        testPhoto.frame = NSRect(x: 182, y: 8, width: 175, height: 28)
        preview.contentView?.addSubview(testPhoto); previewTestButton = testPhoto
        status.frame = NSRect(x: 360, y: 12, width: 155, height: 18)
        let clear = NSButton(title: "Xóa vùng theo dõi", target: self, action: #selector(clearZone))
        clear.frame = NSRect(x: 20, y: 8, width: 160, height: 28)
        preview.contentView?.addSubview(clear)
        let close = NSButton(title: "Xong", target: self, action: #selector(closePreviewButton))
        close.frame = NSRect(x: 520, y: 8, width: 100, height: 28)
        preview.contentView?.addSubview(close)
        previewSession = capture; previewWindow = preview
        preview.center(); preview.makeKeyAndOrderFront(nil)
        previewQueue.async { capture.startRunning() }
        setState("Đang xem trước camera")
    }

    private func closePreview() {
        previewGeneration += 1
        let capture = previewSession; previewSession = nil; zonePreview = nil
        previewPhotoOutput = nil; previewTestButton = nil; previewTestStatus = nil; previewTestBusy = false
        if let previewWindow { previewWindow.delegate = nil; previewWindow.close(); self.previewWindow = nil }
        if let capture { previewQueue.sync { capture.stopRunning() } }
        if currentState == "Đang xem trước camera" { setState("Đã đóng xem trước camera") }
        refreshWindowState()
    }

    @objc private func sendPreviewPhoto() {
        guard !previewTestBusy, let output = previewPhotoOutput, let capture = previewSession else { return }
        guard GuardMailStore.ready() || editMailSettings() else { return }
        do { try GuardMailStore.verifyPassword() }
        catch { previewTestStatus?.stringValue = "Gmail chưa sẵn sàng"; setState(error.localizedDescription); return }
        guard capture.isRunning else { previewTestStatus?.stringValue = "Camera chưa sẵn sàng"; return }
        previewTestBusy = true; previewTestButton?.isEnabled = false
        previewTestStatus?.stringValue = "Đang chụp ảnh…"
        let generation = previewGeneration
        let delegate = PreviewPhotoDelegate { [weak self] result in
            DispatchQueue.main.async {
                guard let self, self.previewGeneration == generation else { return }
                self.previewPhotoDelegate = nil
                switch result {
                case .failure(let error):
                    self.previewTestBusy = false; self.previewTestButton?.isEnabled = true
                    self.previewTestStatus?.stringValue = "Chụp ảnh thất bại"
                    self.setState("Không chụp được ảnh thử: \(error.localizedDescription)")
                case .success(let raw):
                    self.previewTestStatus?.stringValue = "Đang gửi email…"
                    let version = self.stateVersion
                    DispatchQueue.global(qos: .utility).async {
                        let outcome: String
                        do {
                            guard let image = CIImage(data: raw) else { throw GuardError("Ảnh camera không hợp lệ.") }
                            var jpeg: Data?
                            for (maxWidth, quality) in [(640.0, 0.6), (400.0, 0.45), (300.0, 0.35)] {
                                let scale = min(1, maxWidth / Double(image.extent.width))
                                let scaled = image.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
                                if let cg = self.imageContext.createCGImage(scaled, from: scaled.extent) {
                                    jpeg = NSBitmapImageRep(cgImage: cg).representation(using: .jpeg, properties: [.compressionFactor: quality])
                                }
                                if let jpeg, jpeg.count <= 350_000 { break }
                            }
                            guard let jpeg, jpeg.count <= 350_000 else { throw GuardError("Không tạo được ảnh JPEG phù hợp.") }
                            try GuardMailer.send(reason: .testPhoto, jpeg: jpeg)
                            outcome = "Đã gửi ảnh thử. Hãy kiểm tra hộp thư."
                        } catch { outcome = "Gửi ảnh thử thất bại: \(error.localizedDescription)" }
                        DispatchQueue.main.async {
                            guard self.previewGeneration == generation else { return }
                            self.previewTestBusy = false; self.previewTestButton?.isEnabled = true
                            self.previewTestStatus?.stringValue = outcome.hasPrefix("Đã gửi") ? "Đã gửi · kiểm tra mail" : "Gửi thất bại"
                            if self.stateVersion == version { self.setState(outcome) }
                        }
                    }
                }
            }
        }
        previewPhotoDelegate = delegate
        DispatchQueue.main.asyncAfter(deadline: .now() + 12) { [weak self] in
            guard let self, self.previewGeneration == generation, self.previewPhotoDelegate === delegate else { return }
            self.closePreview()
            self.setState("Camera không trả ảnh thử. Hãy mở lại xem camera và thử lại.")
        }
        let settings = AVCapturePhotoSettings()
        output.capturePhoto(with: settings, delegate: delegate)
    }

    private func updateZoneLabel() {
        zoneLabel?.stringValue = zone == nil ? "Chưa có vùng cửa sổ · chọn trong Xem camera" : "Vùng cửa sổ đã bật · bấm Xem camera để chỉnh"
    }
    private func saveZone(_ newZone: GuardZone?) {
        stateLock.lock(); zone = newZone; stateLock.unlock()
        if let newZone, let data = try? JSONEncoder().encode(newZone) { UserDefaults.standard.set(data, forKey: "guardWindowZone") }
        else { UserDefaults.standard.removeObject(forKey: "guardWindowZone") }
        zonePreview?.selected = newZone
        updateZoneLabel()
    }
    @objc private func clearZone() { saveZone(nil) }
    @objc private func closePreviewButton() { closePreview() }

    func windowWillClose(_ notification: Notification) {
        if let closing = notification.object as? NSWindow, closing === previewWindow { closePreview() }
    }

    private func setState(_ message: String) {
        currentState = message
        stateItem.title = message
        statusItem.button?.toolTip = message
        statusLabel?.stringValue = message
        refreshWindowState()
        writeDiagnostics()
    }

    private func writeDiagnostics() {
        stateLock.lock()
        let armed = isArmed, starting = isStarting, frame = lastFrameAt
        stateLock.unlock()
        let age = frame == .distantPast ? -1 : Date().timeIntervalSince(frame)
        let record: [String: Any] = ["state": currentState, "armed": armed, "starting": starting, "scheduleEnabled": scheduleEnabled, "frameAgeSeconds": age, "updatedAt": ISO8601DateFormatter().string(from: Date())]
        if let data = try? JSONSerialization.data(withJSONObject: record) {
            let directory = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Library/Application Support/HomeSentinel Guard", isDirectory: true)
            try? FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            let path = directory.appendingPathComponent("guard-status.json")
            try? data.write(to: path, options: .atomic)
        }
    }

    @objc private func configureMail() {
        _ = editMailSettings()
    }

    private func editMailSettings() -> Bool {
        let current = GuardMailStore.load()
        let form = NSView(frame: NSRect(x: 0, y: 0, width: 420, height: 183))
        func fieldLabel(_ title: String, y: CGFloat) {
            let label = NSTextField(labelWithString: title)
            label.frame = NSRect(x: 0, y: y, width: 420, height: 19)
            label.font = .systemFont(ofSize: 12, weight: .medium)
            form.addSubview(label)
        }
        fieldLabel("Gmail gửi", y: 161)
        fieldLabel("Email nhận cảnh báo (1–5, cách nhau bằng dấu phẩy)", y: 102)
        fieldLabel("App Password", y: 43)
        let sender = NSTextField(frame: NSRect(x: 0, y: 129, width: 420, height: 28))
        sender.placeholderString = "ten@gmail.com"
        sender.stringValue = current?.sender ?? ""
        form.addSubview(sender)
        let recipients = NSTextField(frame: NSRect(x: 0, y: 70, width: 420, height: 28))
        recipients.placeholderString = "email1@gmail.com, email2@gmail.com"
        recipients.stringValue = current?.recipients.joined(separator: ", ") ?? ""
        form.addSubview(recipients)
        let password = NSSecureTextField(frame: NSRect(x: 0, y: 11, width: 420, height: 28))
        password.placeholderString = "Để trống nếu giữ mật khẩu đã lưu"
        form.addSubview(password)
        let alert = NSAlert()
        alert.messageText = "Cấu hình Gmail cảnh báo"
        alert.informativeText = "App Password được lưu trong Keychain của Mac. Ảnh chỉ gửi khi có cảnh báo."
        alert.accessoryView = form
        alert.addButton(withTitle: "Lưu")
        alert.addButton(withTitle: "Hủy")
        while alert.runModal() == .alertFirstButtonReturn {
            do {
                try GuardMailStore.save(sender: sender.stringValue, recipients: recipients.stringValue, appPassword: password.stringValue)
                password.stringValue = ""
                if !isArmed { setState("Gmail đã cấu hình; sẵn sàng canh phòng") }
                return true
            } catch {
                let problem = NSAlert(error: error)
                problem.runModal()
            }
        }
        return false
    }

    private var testTone: NSSound?
    @objc private func testSound() {
        guard alarmTimer == nil else { return }
        testTone?.stop()
        testTone = NSSound(contentsOfFile: "/System/Library/Sounds/Sosumi.aiff", byReference: true)
        if testTone?.play() != true { NSSound.beep() }
    }

    @objc private func testMail() {
        stateLock.lock(); let active = isArmed || isStarting; stateLock.unlock()
        guard !active else { setState("Dừng canh phòng trước khi gửi email thử."); return }
        guard GuardMailStore.ready() || editMailSettings() else { return }
        setState("Đang gửi email thử…")
        let version = stateVersion
        DispatchQueue.global(qos: .utility).async {
            let outcome: String
            do {
                try GuardMailer.send(reason: .test, jpeg: nil)
                outcome = "Đã gửi email thử từ ứng dụng Mac"
            } catch {
                outcome = "Email thử thất bại: \(error.localizedDescription)"
            }
            DispatchQueue.main.async { if self.stateVersion == version { self.setState(outcome) } }
        }
    }

    @objc private func startGuard() {
        if scheduleEnabled || schedulePending {
            scheduleEnabled = false; schedulePending = false
            scheduleNoteLabel.stringValue = "Lịch đã tắt vì bạn bật canh phòng thủ công."
            refreshScheduleUI()
        }
        beginGuard(scheduled: false)
    }

    private func failStart(_ error: Error, scheduled: Bool) {
        if scheduled {
            scheduleEnabled = false; schedulePending = false
            scheduleNoteLabel.stringValue = "Lịch đã tắt vì không bật được canh phòng."
            refreshScheduleUI()
        }
        stopCapture()
        setState(error.localizedDescription)
    }

    private func beginGuard(scheduled: Bool) {
        closePreview()
        stateLock.lock(); let active = isArmed || isStarting; stateLock.unlock()
        guard !active else { return }
        if !scheduled {
            do { try prepareAlerts() }
            catch { failStart(error, scheduled: false); return }
        }
        stateLock.lock()
        let busy = isStarting || isArmed
        if !busy { isStarting = true; lockQueued = false; captureStartedAt = .distantFuture; lastFrameAt = .distantPast; lastSampleAt = .distantPast; previousGray = nil; lastJPEG = nil; lastZoneAlert = .distantPast; personAlerted = false; lastPersonPhotoAt = .distantPast; lastPersonSeenAt = .distantPast; lastPersonMovementAt = .distantPast }
        stateLock.unlock()
        if busy { return }
        stateVersion += 1
        startItem.isEnabled = false
        startButton.isEnabled = false
        setState("Đang mở webcam…")
        Task {
            do {
                let allowed = await withCheckedContinuation { continuation in
                    AVCaptureDevice.requestAccess(for: .video) { continuation.resume(returning: $0) }
                }
                guard allowed else { throw GuardError("Hãy cấp quyền camera cho ứng dụng trong Cài đặt macOS.") }
                DispatchQueue.main.async {
                    self.stateLock.lock(); let stillStarting = self.isStarting; self.stateLock.unlock()
                    guard stillStarting else { return }
                    do { try self.startCapture() }
                    catch { self.failStart(error, scheduled: scheduled) }
                }
            } catch {
                DispatchQueue.main.async { self.failStart(error, scheduled: scheduled) }
            }
        }
    }

    private func startCapture() throws {
        guard let device = AVCaptureDevice.default(for: .video) else { throw GuardError("Không tìm thấy webcam.") }
        let input = try AVCaptureDeviceInput(device: device)
        let capture = AVCaptureSession()
        capture.sessionPreset = .medium
        guard capture.canAddInput(input) else { throw GuardError("Không thể mở webcam.") }
        capture.addInput(input)
        let output = AVCaptureVideoDataOutput()
        output.videoSettings = [kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_32BGRA]
        output.alwaysDiscardsLateVideoFrames = true
        output.setSampleBufferDelegate(self, queue: captureQueue)
        guard capture.canAddOutput(output) else { throw GuardError("Không thể đọc hình từ webcam.") }
        capture.addOutput(output)
        session = capture
        stateLock.lock(); activeOutput = output; captureStartedAt = Date(); stateLock.unlock()
        setState("Đang chờ khung hình đầu tiên để khóa Mac…")
        DispatchQueue.global(qos: .userInitiated).async { capture.startRunning() }
    }

    func captureOutput(_ output: AVCaptureOutput, didOutput sampleBuffer: CMSampleBuffer, from connection: AVCaptureConnection) {
        let now = Date()
        stateLock.lock()
        let active = (isStarting || isArmed) && activeOutput === output
        if !active || now.timeIntervalSince(lastSampleAt) < 1 { stateLock.unlock(); return }
        lastSampleAt = now
        stateLock.unlock()
        guard let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer) else { return }
        CVPixelBufferLockBaseAddress(pixelBuffer, .readOnly)
        guard let base = CVPixelBufferGetBaseAddress(pixelBuffer) else { CVPixelBufferUnlockBaseAddress(pixelBuffer, .readOnly); return }
        let width = CVPixelBufferGetWidth(pixelBuffer), height = CVPixelBufferGetHeight(pixelBuffer)
        let stride = CVPixelBufferGetBytesPerRow(pixelBuffer)
        let pixels = base.assumingMemoryBound(to: UInt8.self)
        var gray = [UInt8](repeating: 0, count: 64 * 48)
        for y in 0..<48 {
            for x in 0..<64 {
                let index = (y * height / 48) * stride + (x * width / 64) * 4
                gray[y * 64 + x] = UInt8((Int(pixels[index]) + Int(pixels[index + 1]) + Int(pixels[index + 2])) / 3)
            }
        }
        CVPixelBufferUnlockBaseAddress(pixelBuffer, .readOnly)
        let image = CIImage(cvPixelBuffer: pixelBuffer)
        var jpeg: Data?
        for (maxWidth, quality) in [(640.0, 0.6), (400.0, 0.45), (300.0, 0.35)] {
            let scale = min(1, maxWidth / Double(width))
            let scaled = image.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
            if let cgImage = imageContext.createCGImage(scaled, from: scaled.extent) {
                jpeg = NSBitmapImageRep(cgImage: cgImage).representation(using: .jpeg, properties: [.compressionFactor: quality])
            }
            if let jpeg, jpeg.count <= 350_000 { break }
        }
        guard let jpeg, jpeg.count <= 350_000 else { return }
        let request = VNDetectHumanRectanglesRequest()
        request.upperBodyOnly = false
        do {
            try VNImageRequestHandler(cvPixelBuffer: pixelBuffer, options: [:]).perform([request])
        } catch {
            DispatchQueue.main.async {
                self.stateLock.lock(); let active = self.activeOutput === output && (self.isStarting || self.isArmed); self.stateLock.unlock()
                if active { self.failStart(GuardError("Không thể nhận diện người; canh phòng đã dừng."), scheduled: self.scheduleEnabled) }
            }
            return
        }
        let people = (request.results ?? []).filter { $0.confidence >= 0.4 }
        stateLock.lock()
        guard activeOutput === output && (isStarting || isArmed) else { stateLock.unlock(); return }
        var personMoved = false
        if let previousGray {
            for observation in people {
                let box = observation.boundingBox
                let x0 = max(0, min(64, Int(floor(box.minX * 64))))
                let x1 = max(0, min(64, Int(ceil(box.maxX * 64))))
                let y0 = max(0, min(48, Int(floor((1 - box.maxY) * 48))))
                let y1 = max(0, min(48, Int(ceil((1 - box.minY) * 48))))
                var total = 0, changed = 0
                if x0 < x1 && y0 < y1 {
                    for y in y0..<y1 { for x in x0..<x1 {
                        let i = y * 64 + x; total += 1
                        if abs(Int(gray[i]) - Int(previousGray[i])) > 30 { changed += 1 }
                    }}
                }
                if total > 0 && Double(changed) / Double(total) > 0.08 { personMoved = true; break }
            }
        }
        let zoneMoved = previousGray.map { prior in zone?.moved(previous: prior, current: gray) ?? false } ?? false
        let shouldSendZone = isArmed && zoneMoved && now.timeIntervalSince(lastZoneAlert) >= 30
        previousGray = gray
        lastJPEG = jpeg
        lastFrameAt = now
        let shouldLock = isStarting && !lockQueued
        if shouldLock { lockQueued = true }
        if !people.isEmpty { lastPersonSeenAt = now }
        else if now.timeIntervalSince(lastPersonSeenAt) >= 5 { personAlerted = false; lastPersonMovementAt = .distantPast }
        if personMoved { lastPersonMovementAt = now }
        let first = isArmed && !people.isEmpty && !personAlerted
        let repeatPhoto = isArmed && !people.isEmpty && personAlerted && now.timeIntervalSince(lastPersonMovementAt) <= 1.5 && now.timeIntervalSince(lastPersonPhotoAt) >= 3
        let shouldAlert = first || repeatPhoto
        if shouldAlert { personAlerted = true; lastPersonPhotoAt = now }
        if shouldSendZone && !shouldAlert { lastZoneAlert = now }
        stateLock.unlock()
        if shouldLock { DispatchQueue.main.async { self.lockMac() } }
        if shouldAlert { DispatchQueue.main.async {
            self.stateLock.lock(); let active = self.activeOutput === output && self.isArmed; self.stateLock.unlock()
            guard active else { return }
            if first { self.startAlarm(reason: "person") }
            self.sendAlert(reason: "person", photo: jpeg)
        } }
        else if shouldSendZone { DispatchQueue.main.async {
            self.stateLock.lock(); let active = self.activeOutput === output && self.isArmed; self.stateLock.unlock()
            if active { self.sendAlert(reason: "window_motion", photo: jpeg) }
        } }
    }

    private func lockMac() {
        stateLock.lock(); let starting = isStarting; stateLock.unlock()
        guard starting else { return }
        do { try ensureKeepAwake() }
        catch { failStart(GuardError("Không thể giữ Mac thức để canh phòng."), scheduled: scheduleEnabled); return }
        // The Mac must require a password immediately when its display turns off.
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/pmset")
        process.arguments = ["displaysleepnow"]
        do {
            try process.run(); process.waitUntilExit()
            guard process.terminationStatus == 0 else { throw GuardError("macOS không tắt được màn hình để khóa máy.") }
            stateLock.lock(); isStarting = false; isArmed = true; startedAt = Date(); stateLock.unlock()
            startItem.isEnabled = false; stopItem.isEnabled = true
            startButton.isEnabled = false; stopButton.isEnabled = true
            setState("Đang canh phòng; màn hình đã tắt")
        } catch {
            failStart(error, scheduled: scheduleEnabled)
        }
    }

    private func checkCamera() {
        checkSchedule()
        stateLock.lock()
        let starting = isStarting, armed = isArmed, queued = lockQueued, start = captureStartedAt, lastFrame = lastFrameAt, lastPerson = lastPersonSeenAt, photo = lastJPEG
        stateLock.unlock()
        if alarmReason == "person" && GuardPersonAlarm.shouldStop(armed: armed, lastSeen: lastPerson, started: personAlarmStarted, now: Date()) { silenceAlarm() }
        if starting && start != .distantFuture && Date().timeIntervalSince(start) > 12 && !queued {
            if scheduleEnabled { scheduleEnabled = false; scheduleNoteLabel.stringValue = "Lịch đã tắt vì webcam không có hình."; refreshScheduleUI() }
            stopCapture(); setState("Webcam không cung cấp khung hình; Mac chưa được khóa.")
        } else if armed && Date().timeIntervalSince(lastFrame) > 5 {
            stateLock.lock(); isArmed = false; stateLock.unlock()
            if scheduleEnabled { scheduleEnabled = false; scheduleNoteLabel.stringValue = "Lịch đã tắt vì camera bị ngắt."; refreshScheduleUI() }
            stopCapture(keepAwakeForSchedule: true)
            sendAlert(reason: "camera_lost", photo: photo)
        }
        if armed && Date().timeIntervalSince(lastFrame) <= 5 {
            let version = stateVersion
            link.poll {
                guard self.stateVersion == version, Date().timeIntervalSince(self.lastRemoteShot) >= 30 else { return }
                self.stateLock.lock(); let frame = self.isArmed ? self.lastJPEG : nil; self.stateLock.unlock()
                guard let frame else { return }
                self.lastRemoteShot = Date()
                self.savePhoto(frame, reason: "pulse")
                if self.alarmTimer == nil { self.setState("Điện thoại báo hoạt động gần đây") }
            }
        }
        writeDiagnostics()
    }

    private func sendAlert(reason: String, photo: Data?) {
        guard let mailReason = GuardMailReason(rawValue: reason) else { return }
        let version = stateVersion
        mailSequence += 1
        let sequence = mailSequence
        if reason == "camera_lost" { startAlarm(reason: "camera_lost") }
        savePhoto(photo, reason: reason)
        if reason == "person" { link.report("person_seen") }
        if reason == "camera_lost" { link.report("camera_lost") }
        guard mailOption.state == .on else {
            setState(reason == "person" ? "Phát hiện người" : reason == "camera_lost" ? "Mất kết nối webcam" : "Có chuyển động trong vùng")
            return
        }
        if mailStatus.failure == nil { setState(reason == "person" ? "Phát hiện người; đang gửi email…" : reason == "window_motion" ? "Cửa sổ có chuyển động; đang gửi email…" : "Camera ngắt; đang gửi email…") }
        DispatchQueue.global(qos: .utility).async {
            let errorMessage: String?
            do { try GuardMailer.send(reason: mailReason, jpeg: photo); errorMessage = nil }
            catch { errorMessage = error.localizedDescription }
            DispatchQueue.main.async {
                let hadFailure = self.mailStatus.failure != nil
                guard self.mailStatus.complete(sequence: sequence, error: errorMessage) else { return }
                guard self.stateVersion == version else { self.refreshWindowState(); return }
                if errorMessage != nil {
                    if !hadFailure && reason != "camera_lost" { NSSound.beep() }
                    self.setState("Không gửi được email cảnh báo")
                } else {
                    self.setState(reason == "camera_lost" ? "Đã gửi cảnh báo camera ngắt" : "Đã gửi ảnh cảnh báo")
                }
            }
        }
    }

    private func startAlarm(reason: String) {
        if alarmTimer != nil {
            guard reason == "camera_lost" && alarmReason == "person" else { return }
            silenceAlarm()
        }
        // Camera loss ends capture before sounding the alarm. Keep Stop available
        // so the owner can dismiss the alarm without restarting the camera.
        stopItem.isEnabled = true
        stopButton.isEnabled = true
        silenceItem.isEnabled = true
        silenceButton.isEnabled = true
        alarmReason = reason
        personAlarmStarted = Date()
        alarmSound = NSSound(contentsOfFile: "/System/Library/Sounds/Sosumi.aiff", byReference: true)
        alarmSound?.volume = 1
        alarmSound?.loops = true
        if alarmSound?.play() != true { alarmSound = nil; NSSound.beep() }
        alarmTimer = Timer.scheduledTimer(withTimeInterval: 0.9, repeats: true) { [weak self] _ in
            guard let self else { return }
            if self.alarmReason == "person" && Date().timeIntervalSince(self.personAlarmStarted) >= 15 { self.silenceAlarm(); return }
            if self.alarmSound == nil { NSSound.beep() }
        }
        refreshWindowState()
    }

    @objc private func silenceAlarm() {
        alarmTimer?.invalidate(); alarmTimer = nil
        alarmSound?.stop(); alarmSound = nil; alarmReason = nil
        silenceItem.isEnabled = false
        silenceButton.isEnabled = false
        stateLock.lock(); let active = isArmed || isStarting; stateLock.unlock()
        if !active && !scheduleEnabled { keepAwake?.terminate(); keepAwake = nil }
        refreshWindowState()
    }

    @objc private func stopGuard() {
        scheduleEnabled = false; schedulePending = false
        scheduleNoteLabel.stringValue = "Ứng dụng phải tiếp tục chạy và Mac phải còn nguồn."
        refreshScheduleUI()
        stopCapture(); silenceAlarm(); setState("Đã dừng canh phòng")
    }

    private func stopCapture(keepAwakeForSchedule: Bool = false) {
        stateVersion += 1
        stateLock.lock()
        isStarting = false; isArmed = false; lockQueued = false
        captureStartedAt = .distantFuture
        activeOutput = nil
        previousGray = nil; lastJPEG = nil; personAlerted = false
        stateLock.unlock()
        let old = session; session = nil
        startItem?.isEnabled = false
        startButton?.isEnabled = false
        if let old {
            DispatchQueue.global(qos: .userInitiated).async {
                old.stopRunning()
                DispatchQueue.main.async { self.startItem?.isEnabled = true; self.startButton?.isEnabled = true }
            }
        } else { startItem?.isEnabled = true; startButton?.isEnabled = true }
        if !keepAwakeForSchedule { keepAwake?.terminate(); keepAwake = nil }
        stopItem?.isEnabled = false
        stopButton?.isEnabled = false
    }

    @objc private func quitGuard() {
        stopCapture(); silenceAlarm(); NSApplication.shared.terminate(nil)
    }
}

private struct GuardError: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

@main
struct HomeSentinelGuardMain {
    static func main() {
        let app = NSApplication.shared
        let guardApp = HomeSentinelGuard()
        app.delegate = guardApp
        app.setActivationPolicy(.regular)
        app.run()
    }
}
