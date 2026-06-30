# Sade Labs RFID Reader

A modern **C# / WPF** desktop application for **Mifare 1K** RFID cards over serial communication, built for the **SonMicro SM130** reader module. The app combines real-time card detection, access control, secure sector management, and personnel data storage on card blocks.

**Developer:** Melikan

---

## Features

### Card Detection & Protocol
- Asynchronous serial I/O via `System.IO.Ports.SerialPort` (default **19200 baud**)
- **SonMicro SPV1** frame parsing with dynamic packet length (`3 + Length + 1`)
- Fragmented RX buffering — frames are assembled before parsing
- UID extraction with **hex byte reversal** (e.g. `76 C4 CF F7` → `F7CFC476`)
- Support for multiple tag types (Mifare 1K, Ultralight, and other SonMicro responses)

### Access Control
- Authorized card list (`HashSet<string>`) with live UI feedback
- **Geçiş Başarılı** (authorized) / **Yetkisiz Kart** (unauthorized) status
- Scrollable access history (`ObservableCollection<CardHistory>`) with timestamps

### Mifare 1K Read / Write (Sector 1)
- **Block 4** — personnel name (16-byte ASCII, null-padded)
- **Block 7** — sector trailer (keys & access bits)
- Authenticate (**0x85**), Read Block (**0x86**), Write Block (**0x89**)
- Custom Key A: `A1 B2 C3 D4 E5 F6`

### Card Preparation (Factory → Custom Keys)
- One-click **Encrypt New Card** flow for blank factory cards
- Authenticates with factory default Key A (`FF FF FF FF FF FF`)
- Writes custom sector trailer to Block 7
- Treats SonMicro **0x55** (*read-after-write failed*) as success for trailer writes (hardware limitation)

### Async Command Architecture
- `TaskCompletionSource<byte[]>` for request/response pairing
- UI thread stays responsive (`Dispatcher.Invoke` / `async-await`)
- Polling pauses during block operations and resumes automatically

---

## Tech Stack

| Layer | Technology |
|--------|------------|
| UI | WPF (.NET 8), XAML, Light theme |
| Serial | `System.IO.Ports` |
| Patterns | Async command/response, RX ring buffer |

---

## Requirements

- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- SonMicro SM130 (or compatible) RFID reader on a COM port

---

## Getting Started

```bash
git clone https://github.com/Melikan/serial-communication.git
cd serial-communication
dotnet restore
dotnet run
```

1. Select **COM port** and **baud rate** (19200 recommended).
2. Click **Bağlan** (Connect).
3. Present a card — UID appears on screen.
4. Use **Authorize**, **Read/Write Name**, or **Encrypt New Card** as needed.

---

## Project Structure

```
├── MainWindow.xaml          # UI layout (reader + history + card prep)
├── MainWindow.xaml.cs       # Serial protocol, access control, Mifare ops
├── CardHistory.cs           # History model for DataGrid binding
├── HexToBrushConverter.cs   # XAML color converter
├── App.xaml / App.xaml.cs
├── Images/logo.png
└── RfidReader.csproj
```

---

## Protocol Reference (Summary)

| Command | ID | Purpose |
|---------|-----|---------|
| Activate / Poll | `0x83` | Detect card, read UID |
| Authenticate | `0x85` | Login to sector (Key A/B) |
| Read Block | `0x86` | Read 16 bytes |
| Write Block | `0x89` | Write 16 bytes |

Checksum: sum of bytes from **Length** through last data byte (mod 256).

---

## License

This project was developed as an internship / lab application. Use and modify at your own discretion.

---

## Author

**Melikan** — RFID integration, serial protocol implementation, and WPF UI.
