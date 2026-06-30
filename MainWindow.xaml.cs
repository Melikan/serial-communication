using System.Collections.ObjectModel;
using System.IO.Ports;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace RfidReader;

public partial class MainWindow : Window
{
    private const string SuccessColor = "#28A745";
    private const string UnauthorizedColor = "#C82323";

    private const byte CmdActivateTag = 0x83;
    private const byte CmdAuthenticate = 0x85;
    private const byte CmdReadBlock = 0x86;
    private const byte CmdWriteBlock = 0x89;
    private const byte AuthKeyTypeA = 0xAA;
    private const byte AuthSuccessCode = 0x4C;
    private const byte NoTagTypeByte = 0x4E;
    private const byte SectorTrailerWriteOkCode = 0x55;

    private const byte TargetBlock = 4;
    private const byte SectorTrailerBlock = 7;
    private static readonly byte[] PollCommand = { 0xFF, 0x00, 0x01, 0x83, 0x84 };
    private static readonly byte[] Sector1KeyA = { 0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6 };
    private static readonly byte[] FactoryDefaultKeyA = { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
    private static readonly byte[] Sector1TrailerData =
    {
        0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6,
        0xFF, 0x07, 0x80, 0x69,
        0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF
    };

    private const int UidStartIndex = 5;
    private const int UidByteCount = 4;
    private const int MinCardPacketLength = UidStartIndex + UidByteCount;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(3);

    private readonly HashSet<string> _authorizedCards = new();
    private readonly ObservableCollection<CardHistory> _cardHistory = new();

    private SerialPort? _serialPort;
    private readonly DispatcherTimer _pollTimer;
    private readonly List<byte> _rxBuffer = new();
    private readonly object _rxBufferLock = new();
    private readonly object _serialWriteLock = new();
    private readonly object _commandLock = new();

    private TaskCompletionSource<byte[]>? _responseTcs;
    private bool _isCommandSessionActive;
    private bool _isCardOperationRunning;

    private string _lastDisplayedUid = string.Empty;
    private string _currentUid = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        HistoryDataGrid.ItemsSource = _cardHistory;

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _pollTimer.Tick += PollTimer_Tick;
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        RefreshPortList();
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        Disconnect();
    }

    private void RefreshPortList()
    {
        var selected = PortComboBox.SelectedItem as string;
        PortComboBox.Items.Clear();

        var ports = SerialPort.GetPortNames().OrderBy(p => p).ToArray();
        foreach (var port in ports)
            PortComboBox.Items.Add(port);

        if (!string.IsNullOrEmpty(selected) && ports.Contains(selected))
            PortComboBox.SelectedItem = selected;
        else if (ports.Length > 0)
            PortComboBox.SelectedIndex = 0;
    }

    private int GetSelectedBaudRate()
    {
        if (BaudRateComboBox.SelectedItem is System.Windows.Controls.ComboBoxItem item &&
            item.Tag is string tag &&
            int.TryParse(tag, out int baud))
        {
            return baud;
        }

        return 19200;
    }

    private void ConnectButton_Click(object sender, RoutedEventArgs e)
    {
        if (PortComboBox.SelectedItem is not string portName)
        {
            MessageBox.Show("Lütfen bir COM portu seçin.", "Uyarı",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            Disconnect();

            _serialPort = new SerialPort(portName, GetSelectedBaudRate())
            {
                DataBits = 8,
                Parity = Parity.None,
                StopBits = StopBits.One,
                Handshake = Handshake.None,
                ReadTimeout = 500,
                WriteTimeout = 500
            };

            _serialPort.DataReceived += SerialPort_DataReceived;
            _serialPort.Open();

            lock (_rxBufferLock)
                _rxBuffer.Clear();
            _lastDisplayedUid = string.Empty;
            _currentUid = string.Empty;

            ConnectButton.IsEnabled = false;
            DisconnectButton.IsEnabled = true;
            PortComboBox.IsEnabled = false;
            BaudRateComboBox.IsEnabled = false;

            SetConnectionStatus("Bağlandı — Kart bekleniyor...", true);
            UpdateWaitingDisplay("Kart Bekleniyor...");
            UpdateOperationButtonsState();

            _pollTimer.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Bağlantı kurulamadı:\n{ex.Message}", "Hata",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Disconnect();
        }
    }

    private void DisconnectButton_Click(object sender, RoutedEventArgs e)
    {
        Disconnect();
    }

    private void AuthorizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_currentUid))
            return;

        _authorizedCards.Add(_currentUid);

        var brush = CreateBrush(SuccessColor);
        UidTextBlock.Foreground = brush;
        AccessStatusTextBlock.Text = "Yetkilendirildi";
        AccessStatusTextBlock.Foreground = brush;
        AuthorizeButton.IsEnabled = false;
    }

    private async void EncryptNewCardButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteCardDataOperationAsync(async () =>
        {
            SetConnectionStatus("Yeni kart şifreleniyor...", true);

            await ActivateCardAsync();
            await AuthenticateBlockAsync(SectorTrailerBlock, FactoryDefaultKeyA);
            await WriteSectorTrailerBlockAsync(SectorTrailerBlock, Sector1TrailerData);

            MessageBox.Show(
                "Kart başarıyla şifrelendi ve sisteme hazır!",
                "Şifreleme Tamamlandı",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            SetConnectionStatus("Kart şifreleme tamamlandı.", true);
        }, requireUid: false);
    }

    private async void ReadFromCardButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteCardDataOperationAsync(async () =>
        {
            SetConnectionStatus("Karttan okunuyor...", true);

            await ActivateCardAsync();
            await AuthenticateBlockAsync();
            byte[] blockData = await ReadBlockAsync(TargetBlock);

            string name = Encoding.ASCII.GetString(blockData).TrimEnd('\0');
            PersonnelNameTextBox.Text = name;
            SetConnectionStatus("Karttan okuma tamamlandı.", true);
        });
    }

    private async void WriteToCardButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteCardDataOperationAsync(async () =>
        {
            SetConnectionStatus("Karta yazılıyor...", true);

            byte[] blockData = PrepareBlockData(PersonnelNameTextBox.Text);

            await ActivateCardAsync();
            await AuthenticateBlockAsync();
            await WriteBlockAsync(TargetBlock, blockData);

            MessageBox.Show("Başarıyla Yazıldı", "Bilgi",
                MessageBoxButton.OK, MessageBoxImage.Information);
            SetConnectionStatus("Karta yazma tamamlandı.", true);
        });
    }

    private async Task ExecuteCardDataOperationAsync(Func<Task> operation, bool requireUid = true)
    {
        if (_serialPort?.IsOpen != true)
        {
            MessageBox.Show("Önce okuyucuya bağlanın.", "Uyarı",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (requireUid && string.IsNullOrEmpty(_currentUid))
        {
            MessageBox.Show("Lütfen önce kartı okuyucuya okutun.", "Uyarı",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (_isCardOperationRunning)
            return;

        _isCardOperationRunning = true;
        _pollTimer.Stop();
        SetCardOperationButtonsEnabled(true);

        try
        {
            await operation();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Kart İşlemi Hatası",
                MessageBoxButton.OK, MessageBoxImage.Error);
            SetConnectionStatus($"Kart işlemi hatası: {ex.Message}", true);
        }
        finally
        {
            lock (_commandLock)
            {
                _isCommandSessionActive = false;
                _responseTcs = null;
            }

            lock (_rxBufferLock)
                _rxBuffer.Clear();

            _isCardOperationRunning = false;
            SetCardOperationButtonsEnabled(false);
            UpdateOperationButtonsState();

            if (_serialPort?.IsOpen == true)
                _pollTimer.Start();
        }
    }

    private async Task ActivateCardAsync()
    {
        byte[] response = await SendCommandAndWaitResponseAsync(PollCommand);

        if (IsNoTagResponse(response))
            throw new InvalidOperationException("Kart bulunamadı. Lütfen kartı okuyucuda tutun.");

        if (!IsCardPresentResponse(response))
            throw new InvalidOperationException("Kart aktivasyonu başarısız.");
    }

    private async Task AuthenticateBlockAsync()
    {
        await AuthenticateBlockAsync(TargetBlock, Sector1KeyA);
    }

    private async Task AuthenticateBlockAsync(byte blockNumber, byte[] keyA)
    {
        byte[] command = BuildAuthenticateCommand(blockNumber, keyA);
        byte[] response = await SendCommandAndWaitResponseAsync(command);

        if (!IsAuthenticateSuccess(response))
            throw new InvalidOperationException("Kimlik doğrulama başarısız (AUTHENTICATION FAILED).");
    }

    private async Task<byte[]> ReadBlockAsync(byte blockNumber)
    {
        byte[] command = BuildReadBlockCommand(blockNumber);
        byte[] response = await SendCommandAndWaitResponseAsync(command);

        byte[]? data = ExtractReadBlockData(response);
        if (data is null)
            throw new InvalidOperationException("Blok okuma başarısız.");

        return data;
    }

    private async Task WriteBlockAsync(byte blockNumber, byte[] data)
    {
        if (data.Length != 16)
            throw new ArgumentException("Yazılacak veri tam 16 byte olmalıdır.");

        byte[] command = BuildWriteBlockCommand(blockNumber, data);
        byte[] response = await SendCommandAndWaitResponseAsync(command);

        if (!IsWriteBlockSuccess(response))
            throw new InvalidOperationException("Blok yazma başarısız.");
    }

    private async Task WriteSectorTrailerBlockAsync(byte blockNumber, byte[] data)
    {
        if (data.Length != 16)
            throw new ArgumentException("Yazılacak veri tam 16 byte olmalıdır.");

        byte[] command = BuildWriteBlockCommand(blockNumber, data);
        byte[] response = await SendCommandAndWaitResponseAsync(command);

        if (!IsSectorTrailerWriteSuccess(response))
            throw new InvalidOperationException("Sektör kilidi yazılamadı.");
    }

    private async Task<byte[]> SendCommandAndWaitResponseAsync(byte[] command)
    {
        if (_serialPort is null || !_serialPort.IsOpen)
            throw new InvalidOperationException("Seri port bağlı değil.");

        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_commandLock)
        {
            _isCommandSessionActive = true;
            _responseTcs = tcs;
        }

        lock (_rxBufferLock)
            _rxBuffer.Clear();

        lock (_serialWriteLock)
            _serialPort.Write(command, 0, command.Length);

        using var timeoutCts = new CancellationTokenSource(CommandTimeout);
        var timeoutTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);

        var completed = await Task.WhenAny(tcs.Task, timeoutTask).ConfigureAwait(true);
        if (completed != tcs.Task)
        {
            lock (_commandLock)
            {
                if (ReferenceEquals(_responseTcs, tcs))
                    _responseTcs = null;
            }
            throw new TimeoutException("Cihazdan yanıt alınamadı.");
        }

        byte[] response = await tcs.Task.ConfigureAwait(true);

        lock (_commandLock)
        {
            if (ReferenceEquals(_responseTcs, tcs))
                _responseTcs = null;
        }

        return response;
    }

    private static byte[] BuildFrame(byte command, params byte[] data)
    {
        int length = 1 + data.Length;
        int frameLength = 3 + length + 1;
        var frame = new byte[frameLength];
        frame[0] = 0xFF;
        frame[1] = 0x00;
        frame[2] = (byte)length;
        frame[3] = command;

        if (data.Length > 0)
            Array.Copy(data, 0, frame, 4, data.Length);

        frame[^1] = CalculateChecksum(frame, 2, length + 1);
        return frame;
    }

    private static byte CalculateChecksum(byte[] buffer, int startIndex, int count)
    {
        int sum = 0;
        for (int i = startIndex; i < startIndex + count; i++)
            sum += buffer[i];

        return (byte)(sum & 0xFF);
    }

    private static byte[] BuildAuthenticateCommand(byte blockNumber, byte[] keyA)
    {
        if (keyA.Length != 6)
            throw new ArgumentException("Key A tam 6 byte olmalıdır.");

        return BuildFrame(CmdAuthenticate, blockNumber, AuthKeyTypeA,
            keyA[0], keyA[1], keyA[2], keyA[3], keyA[4], keyA[5]);
    }

    private static byte[] BuildReadBlockCommand(byte blockNumber)
    {
        return BuildFrame(CmdReadBlock, blockNumber);
    }

    private static byte[] BuildWriteBlockCommand(byte blockNumber, byte[] data)
    {
        if (data.Length != 16)
            throw new ArgumentException("Yazılacak veri tam 16 byte olmalıdır.");

        var payload = new byte[17];
        payload[0] = blockNumber;
        Array.Copy(data, 0, payload, 1, 16);
        return BuildFrame(CmdWriteBlock, payload);
    }

    private static byte[] PrepareBlockData(string text)
    {
        var data = new byte[16];
        byte[] ascii = Encoding.ASCII.GetBytes(text ?? string.Empty);
        Array.Copy(ascii, data, Math.Min(ascii.Length, 16));
        return data;
    }

    private static bool IsAuthenticateSuccess(byte[] response)
    {
        return response.Length >= 5
               && response[3] == CmdAuthenticate
               && response[4] == AuthSuccessCode;
    }

    private static bool IsNoTagResponse(byte[] response)
    {
        return response.Length >= 6
               && response[3] == CmdActivateTag
               && response[4] == NoTagTypeByte;
    }

    private static bool IsCardPresentResponse(byte[] response)
    {
        return response.Length >= MinCardPacketLength
               && response[3] == CmdActivateTag
               && response[4] != NoTagTypeByte;
    }

    private static byte[]? ExtractReadBlockData(byte[] response)
    {
        if (response.Length < 22 || response[3] != CmdReadBlock || response[2] != 0x12)
            return null;

        var data = new byte[16];
        Array.Copy(response, 5, data, 0, 16);
        return data;
    }

    private static bool IsWriteBlockSuccess(byte[] response)
    {
        return response.Length >= 22
               && response[3] == CmdWriteBlock
               && response[2] == 0x12;
    }

    private static bool IsSectorTrailerWriteSuccess(byte[] response)
    {
        if (IsWriteBlockSuccess(response))
            return true;

        // Sector trailer: doğrulama okuması yapılamaz, 0x55 ('U') = yazma başarılı.
        return response.Length >= 5
               && response[3] == CmdWriteBlock
               && response[2] == 0x02
               && response[4] == SectorTrailerWriteOkCode;
    }

    private void Disconnect()
    {
        _pollTimer.Stop();

        if (_serialPort is not null)
        {
            try
            {
                _serialPort.DataReceived -= SerialPort_DataReceived;
                if (_serialPort.IsOpen)
                    _serialPort.Close();
            }
            catch
            {
                // Port kapatılırken oluşabilecek hataları yut
            }
            finally
            {
                _serialPort.Dispose();
                _serialPort = null;
            }
        }

        lock (_commandLock)
        {
            _isCommandSessionActive = false;
            _responseTcs?.TrySetCanceled();
            _responseTcs = null;
        }

        lock (_rxBufferLock)
            _rxBuffer.Clear();

        _lastDisplayedUid = string.Empty;
        _currentUid = string.Empty;
        _isCardOperationRunning = false;

        ConnectButton.IsEnabled = true;
        DisconnectButton.IsEnabled = false;
        PortComboBox.IsEnabled = true;
        BaudRateComboBox.IsEnabled = true;
        AuthorizeButton.IsEnabled = false;
        WriteToCardButton.IsEnabled = false;
        ReadFromCardButton.IsEnabled = false;
        EncryptNewCardButton.IsEnabled = false;

        SetConnectionStatus("Bağlantı kesildi", false);
        UpdateIdleDisplay();
    }

    private void PollTimer_Tick(object? sender, EventArgs e)
    {
        if (_isCardOperationRunning)
            return;

        try
        {
            if (_serialPort?.IsOpen == true)
            {
                lock (_serialWriteLock)
                    _serialPort.Write(PollCommand, 0, PollCommand.Length);
            }
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                SetConnectionStatus($"Gönderim hatası: {ex.Message}", false);
                Disconnect();
            });
        }
    }

    private void SerialPort_DataReceived(object sender, SerialDataReceivedEventArgs e)
    {
        try
        {
            if (_serialPort is null || !_serialPort.IsOpen)
                return;

            int bytesToRead = _serialPort.BytesToRead;
            if (bytesToRead <= 0)
                return;

            var incoming = new byte[bytesToRead];
            _serialPort.Read(incoming, 0, bytesToRead);

            lock (_rxBufferLock)
            {
                _rxBuffer.AddRange(incoming);
                ProcessRxBuffer();
            }
        }
        catch (Exception ex)
        {
            lock (_rxBufferLock)
                _rxBuffer.Clear();

            Dispatcher.Invoke(() => SetConnectionStatus($"Okuma hatası: {ex.Message}", false));
        }
    }

    private void ProcessRxBuffer()
    {
        try
        {
            while (TryDequeueFrame(_rxBuffer, out byte[] frame))
            {
                if (_isCommandSessionActive)
                {
                    var tcs = _responseTcs;
                    if (tcs is not null && !tcs.Task.IsCompleted)
                        tcs.TrySetResult(frame);
                    continue;
                }

                if (frame.Length >= 5 && frame[3] == CmdActivateTag)
                    ProcessUidFrame(frame);
            }
        }
        catch (Exception ex)
        {
            _rxBuffer.Clear();
            Dispatcher.Invoke(() => SetConnectionStatus($"Parse hatası: {ex.Message}", false));
        }
    }

    private static bool TryDequeueFrame(List<byte> buffer, out byte[] frame)
    {
        frame = Array.Empty<byte>();

        while (buffer.Count > 0)
        {
            int frameStart = FindFrameStartIndex(buffer);
            if (frameStart < 0)
            {
                buffer.Clear();
                return false;
            }

            if (frameStart > 0)
            {
                buffer.RemoveRange(0, frameStart);
                continue;
            }

            if (buffer.Count < 3)
                return false;

            int payloadLength = buffer[2];
            if (payloadLength < 1 || payloadLength > 64)
            {
                buffer.RemoveAt(0);
                continue;
            }

            int totalPacketLength = 3 + payloadLength + 1;

            if (buffer.Count < totalPacketLength)
                return false;

            if (buffer[0] != 0xFF || buffer[1] != 0x00)
            {
                buffer.RemoveAt(0);
                continue;
            }

            frame = buffer.Take(totalPacketLength).ToArray();
            buffer.RemoveRange(0, totalPacketLength);
            return true;
        }

        return false;
    }

    private void ProcessUidFrame(byte[] frame)
    {
        if (frame[3] != CmdActivateTag)
            return;

        if (frame[4] == NoTagTypeByte)
        {
            Dispatcher.Invoke(() =>
            {
                if (!string.IsNullOrEmpty(_lastDisplayedUid))
                {
                    _lastDisplayedUid = string.Empty;
                    _currentUid = string.Empty;
                    UpdateWaitingDisplay("Kart Bekleniyor...");
                    SetConnectionStatus("Bağlandı — Kart bekleniyor...", true);
                    UpdateOperationButtonsState();
                }
            });
            return;
        }

        if (frame.Length < MinCardPacketLength)
            return;

        string uid = FormatUidReversed(frame[5], frame[6], frame[7], frame[8]);

        Dispatcher.Invoke(() => HandleCardDetected(uid));
    }

    private void HandleCardDetected(string uid)
    {
        bool isNewUid = _lastDisplayedUid != uid;
        _lastDisplayedUid = uid;
        _currentUid = uid;

        bool isAuthorized = _authorizedCards.Contains(uid);
        string statusText = isAuthorized ? "Geçiş Başarılı" : "Yetkisiz Kart";
        string colorHex = isAuthorized ? SuccessColor : UnauthorizedColor;
        var brush = CreateBrush(colorHex);

        UidTextBlock.Text = uid;
        UidTextBlock.FontSize = 40;
        UidTextBlock.Foreground = brush;

        AccessStatusTextBlock.Text = statusText;
        AccessStatusTextBlock.Foreground = brush;

        AuthorizeButton.IsEnabled = !isAuthorized;
        UpdateOperationButtonsState();

        SetConnectionStatus($"Kart okundu — UID: {uid}", true);

        if (isNewUid)
        {
            _cardHistory.Insert(0, new CardHistory
            {
                Time = DateTime.Now.ToString("HH:mm:ss"),
                Uid = uid,
                Status = statusText,
                Color = colorHex
            });
        }
    }

    private void UpdateWaitingDisplay(string message)
    {
        UidTextBlock.Text = message;
        UidTextBlock.FontSize = 32;
        UidTextBlock.Foreground = CreateBrush("#6C757D");
        AccessStatusTextBlock.Text = string.Empty;
        AuthorizeButton.IsEnabled = false;
        UpdateOperationButtonsState();
    }

    private void UpdateIdleDisplay()
    {
        UidTextBlock.Text = "Bağlantı bekleniyor...";
        UidTextBlock.FontSize = 28;
        UidTextBlock.Foreground = CreateBrush("#ADB5BD");
        AccessStatusTextBlock.Text = string.Empty;
        AuthorizeButton.IsEnabled = false;
        WriteToCardButton.IsEnabled = false;
        ReadFromCardButton.IsEnabled = false;
        EncryptNewCardButton.IsEnabled = false;
    }

    private void UpdateOperationButtonsState()
    {
        bool connected = _serialPort?.IsOpen == true && !_isCardOperationRunning;

        EncryptNewCardButton.IsEnabled = connected;

        bool canUseDataBlocks = connected && !string.IsNullOrEmpty(_currentUid);
        WriteToCardButton.IsEnabled = canUseDataBlocks;
        ReadFromCardButton.IsEnabled = canUseDataBlocks;
    }

    private void SetCardOperationButtonsEnabled(bool operationInProgress)
    {
        if (operationInProgress)
        {
            WriteToCardButton.IsEnabled = false;
            ReadFromCardButton.IsEnabled = false;
            EncryptNewCardButton.IsEnabled = false;
            AuthorizeButton.IsEnabled = false;
            DisconnectButton.IsEnabled = false;
            return;
        }

        DisconnectButton.IsEnabled = _serialPort?.IsOpen == true;
        UpdateOperationButtonsState();

        if (!string.IsNullOrEmpty(_currentUid))
            AuthorizeButton.IsEnabled = !_authorizedCards.Contains(_currentUid);
    }

    private static int FindFrameStartIndex(List<byte> buffer)
    {
        for (int i = 0; i < buffer.Count - 1; i++)
        {
            if (buffer[i] == 0xFF && buffer[i + 1] == 0x00)
                return i;
        }

        if (buffer.Count > 0 && buffer[^1] == 0xFF)
            return buffer.Count - 1;

        return -1;
    }

    private static string FormatUidReversed(byte b5, byte b6, byte b7, byte b8)
    {
        return $"{b8:X2}{b7:X2}{b6:X2}{b5:X2}";
    }

    private static SolidColorBrush CreateBrush(string hex)
    {
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)!);
    }

    private void SetConnectionStatus(string message, bool connected)
    {
        StatusTextBlock.Text = message;
        StatusIndicator.Fill = connected
            ? CreateBrush(SuccessColor)
            : CreateBrush("#ADB5BD");
    }
}
