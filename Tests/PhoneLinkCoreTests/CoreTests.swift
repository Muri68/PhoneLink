import XCTest
@testable import PhoneLinkCore

final class CoreTests: XCTestCase {
    func testDevices() {
        let d = Device.parse("List of devices attached\nABC123  device usb:1-1 product:x model:CPH2743 device:y\n192.168.1.5:5555 unauthorized transport_id:2\n")
        XCTAssertEqual(d.map(\.serial), ["ABC123", "192.168.1.5:5555"])
        XCTAssertEqual(d[0].model, "CPH2743")
        XCTAssertTrue(d[0].ready); XCTAssertFalse(d[0].isWireless)
        XCTAssertFalse(d[1].ready); XCTAssertTrue(d[1].isWireless)
    }

    func testOldAddressIsHidden() {
        let new = "192.168.1.81:5555 device model:CPH2743\n", old = "192.168.1.92:5555 offline\n"
        let usb = "ABC123 device model:CPH2743\n", other = "XYZ unauthorized usb:1\n"
        func list(_ s: String...) -> [String] { Device.usable(Device.parse(s.joined())).map(\.serial) }
        XCTAssertEqual(list(new, old), ["192.168.1.81:5555"])
        XCTAssertEqual(list(usb, new, old), ["ABC123", "192.168.1.81:5555"]) // cable and Wi-Fi are both real choices
        XCTAssertEqual(list(old), ["192.168.1.92:5555"]) // alone, it explains why nothing works
        XCTAssertEqual(list(new, other), ["192.168.1.81:5555", "XYZ"]) // still needs its Allow prompt
    }

    func testNamesAndQuoting() {
        XCTAssertEqual(freeName("a.jpg") { ["a.jpg", "a (2).jpg"].contains($0) }, "a (3).jpg")
        XCTAssertEqual(freeName("notes") { $0 == "notes" }, "notes (2)")
        let nasty = "it's $(touch x) & co.txt"
        XCTAssertEqual(runSync("/bin/sh", ["-c", "printf %s " + shellQuote(nasty)]).text, nasty)
    }

    func testFindsOnlyOurPhone() {
        let out = "List of discovered mdns services\nadb-abcd12341-x\t_adb._tcp\t10.0.0.9:5555\nadb-abcd1234-bTu0cv\t_adb-tls-connect._tcp\t10.0.0.7:41000\nadb-abcd1234-bTu0cv\t_adb._tcp\t192.168.1.81:5555\n"
        XCTAssertEqual(wirelessAddress(of: "abcd1234", in: out), "192.168.1.81:5555")
        XCTAssertNil(wirelessAddress(of: "other", in: out))
        XCTAssertNil(wirelessAddress(of: "", in: out))
    }

    func testBattery() {
        let out = "  Capacity level: 3\n  AC powered: false\n  USB powered: true\n  level: 87\n  scale: 100\n"
        XCTAssertEqual(Battery.parse(out), Battery(level: 87, charging: true))
        XCTAssertEqual(Battery.parse("  AC powered: false\n  level: 9"), Battery(level: 9, charging: false))
        XCTAssertNil(Battery.parse("error: device offline"))
    }

    private func record(_ id: Int, _ text: String, flags: String = "0", importance: String = "HIGH", extra: String = "", when: Int = 1) -> String {
        """
            NotificationRecord(0x01: pkg=com.chat user=UserHandle{0} id=\(id) tag=null: Notification(channel=a\(extra) vis=PRIVATE))
              flags=\(flags)
              key=0|com.chat|\(id)|null|10
                    when=\(when)/\(when)
                        android.title=String (Amina (work))
                        android.text=SpannableString (\(text))
                    when=9/9
                        android.title=String (Chat)
                        android.text=String (1 new message)
              mImportance=\(importance)
              mIntercept=false

        """
    }

    func testNotifications() throws {
        let n = try XCTUnwrap(PhoneNotification.parse(record(1, "x = (y) ₦") + record(2, "two") + "END"))
        XCTAssertEqual(n.count, 2)
        XCTAssertEqual([n[0].title, n[0].text, n[0].package, n[0].when], ["Amina (work)", "x = (y) ₦", "com.chat", "1/1"])
        XCTAssertTrue(n[0].worthShowing)
        XCTAssertNil(PhoneNotification.parse(record(1, "cut off")))
        XCTAssertEqual(PhoneNotification.parse("END"), [])
        func shows(_ r: String) -> Bool { PhoneNotification.parse(r + "END")![0].worthShowing }
        XCTAssertFalse(shows(record(1, "a", flags: "GROUP_SUMMARY")))
        XCTAssertFalse(shows(record(1, "a", importance: "LOW")))
        XCTAssertFalse(shows(record(1, "a", flags: "ONGOING_EVENT|NO_CLEAR")))
        XCTAssertTrue(shows(record(1, "a", flags: "ONGOING_EVENT|NO_CLEAR", extra: " category=call")))
        XCTAssertFalse(shows(record(1, "a").replacingOccurrences(of: "mIntercept=false", with: "mIntercept=true")))
    }

    func testOnlyNewNotifications() {
        func look(_ r: String...) -> [PhoneNotification] { PhoneNotification.parse(r.joined() + "END")! }
        var t = NotificationTracker()
        XCTAssertEqual(t.update(look(record(1, "old"))).new, [])
        XCTAssertEqual(t.update(look(record(1, "old"), record(2, "hi"))).new.map(\.text), ["hi"])
        XCTAssertEqual(t.update(look(record(1, "old"), record(2, "hi"))).new, [])
        XCTAssertEqual(t.update(look(record(1, "old"), record(2, "hi", when: 2))).new.map(\.text), ["hi"]) // sent twice
        let r = t.update(look(record(1, "old")))
        XCTAssertEqual(r.new, []); XCTAssertEqual(r.gone, ["0|com.chat|2|null|10"])
    }

    func testAppNames() {
        let out = "[server] INFO: List of apps:\n * App Market      com.heytap.market\n - WhatsApp        com.whatsapp\n"
        XCTAssertEqual(parseApps(out), ["com.heytap.market": "App Market", "com.whatsapp": "WhatsApp"])
    }

    func testRunTimesOut() {
        let t = Date()
        XCTAssertFalse(runSync("/bin/sleep", ["20"], timeout: 0.3).ok)
        XCTAssertLessThan(Date().timeIntervalSince(t), 5)
    }

    /// Fake phone: drops the first connection like adb does, then speaks the real wire format.
    func testClipboardBothWays() throws {
        let l = socket(AF_INET, SOCK_STREAM, 0)
        var a = sockaddr_in(); a.sin_family = sa_family_t(AF_INET); a.sin_addr.s_addr = inet_addr("127.0.0.1")
        var len = socklen_t(MemoryLayout<sockaddr_in>.size)
        withUnsafeMutablePointer(to: &a) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
            XCTAssertEqual(Darwin.bind(l, $0, len), 0); XCTAssertEqual(listen(l, 4), 0); getsockname(l, $0, &len)
        } }
        let sentToPhone = "Mac → phone ₦ 🙂", fromPhone = "phone → Mac é"
        let expected = ClipboardProtocol.setClipboard(sentToPhone)!
        XCTAssertEqual(expected.prefix(10), Data([9, 0, 0, 0, 0, 0, 0, 0, 0, 0]))
        let phoneDone = expectation(description: "phone got text"), macDone = expectation(description: "mac got text")
        Thread.detachNewThread {
            close(accept(l, nil, nil))
            let c = accept(l, nil, nil)
            let raw = Array(fromPhone.utf8)
            // dummy byte, an ack (type 1 + 8 bytes), then a clipboard message split in two
            var msg: [UInt8] = [0, 1] + [UInt8](repeating: 0, count: 8) + [0, 0, 0, 0, UInt8(raw.count)] + raw
            let tail = msg.suffix(5); msg.removeLast(5)
            send(c, msg, msg.count, 0); usleep(50_000); send(c, Array(tail), 5, 0)
            var got = Data(); var buf = [UInt8](repeating: 0, count: 1024)
            while got.count < expected.count { let n = recv(c, &buf, 1024, 0); if n <= 0 { break }; got.append(contentsOf: buf[0..<n]) }
            XCTAssertEqual(got, expected); phoneDone.fulfill(); close(c); close(l)
        }
        let ch = ClipboardChannel()
        XCTAssertTrue(ch.connect(port: UInt16(bigEndian: a.sin_port)))
        ch.send(sentToPhone)
        Thread.detachNewThread { ch.readLoop { XCTAssertEqual($0, fromPhone); macDone.fulfill() }; ch.close() }
        wait(for: [phoneDone, macDone], timeout: 10)
    }

    func testMatchApps() {
        let names = ["b.x": "Clock", "a.x": "Clock", "c.x": "WhatsApp", "d.x": "Café"]
        XCTAssertEqual(matchApps(names, "", recent: []), ["d.x", "a.x", "b.x", "c.x"])
        XCTAssertEqual(matchApps(names, "", recent: ["c.x", "gone.x"]), ["c.x", "d.x", "a.x", "b.x"])
        XCTAssertEqual(matchApps(names, " cafe ", recent: ["c.x"]), ["d.x"])
        XCTAssertEqual(matchApps(names, "zzz", recent: ["c.x"]), [])
    }
}
