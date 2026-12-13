using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Messenger;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<ChatEntry> messages = new();
    private PeerNode? node;
    private Task send = Task.CompletedTask;
    private bool closing;
    private bool closeReady;

    public MainWindow()
    {
        InitializeComponent();
        MessageList.ItemsSource = messages;
        PeerList.SelectionChanged += (_, _) => UpdateSendButton();
        MessageInput.TextChanged += (_, _) => UpdateSendButton();
        SendButton.Click += SendClicked;
        Closing += CloseRequested;

        try
        {
            node = new PeerNode(NetworkSettings.Load());
            node.PeersChanged += () => OnUi(RefreshPeers);
            node.MessageReceived += entry => OnUi(() => ShowMessage(entry));
            EndpointText.Text = $"Этот узел: {node.Endpoint}";
            Title = $"Мессенджер — {node.Endpoint}";
            StatusText.Text = "Поиск узлов…";
            node.Start();
        }
        catch (Exception error) when (error is IOException or SocketException or JsonException
                                      or InvalidDataException or NetworkInformationException or UnauthorizedAccessException)
        {
            ErrorLog.Record("Запуск узла", error);
            StatusText.Text = $"Не удалось запустить узел. {error.Message}\nЖурнал: {ErrorLog.FilePath}";
            MessageInput.IsEnabled = false;
        }

        UpdateSendButton();
    }

    private void OnUi(Action action) => Dispatcher.BeginInvoke(() =>
    {
        if (!closing)
            action();
    });

    private void RefreshPeers()
    {
        var selected = (PeerList.SelectedItem as Peer)?.Id;
        var current = node?.Snapshot() ?? [];
        PeerList.ItemsSource = current;
        PeerList.SelectedItem = current.FirstOrDefault(peer => peer.Id == selected) ?? current.FirstOrDefault();

        if (current.Length == 0)
            StatusText.Text = "Поиск узлов…";
        else if (StatusText.Text == "Поиск узлов…")
            StatusText.Text = "Выберите получателя и введите сообщение.";
    }

    private void UpdateSendButton() =>
        SendButton.IsEnabled = !closing && node is not null && send.IsCompleted &&
                               PeerList.SelectedItem is Peer && !string.IsNullOrWhiteSpace(MessageInput.Text);

    private async void SendClicked(object sender, RoutedEventArgs args)
    {
        if (!SendButton.IsEnabled || node is null || PeerList.SelectedItem is not Peer peer)
            return;

        send = SendMessageAsync(node, peer, MessageInput.Text);
        UpdateSendButton();
        await send;
        UpdateSendButton();
    }

    private async Task SendMessageAsync(PeerNode service, Peer peer, string text)
    {
        try
        {
            StatusText.Text = "Отправка…";
            await service.SendAsync(peer, text);
            if (!closing)
            {
                ShowMessage(new ChatEntry(DateTimeOffset.Now, $"Вы → {peer.AddressLabel}", text));
                if (MessageInput.Text == text)
                    MessageInput.Clear();
                StatusText.Text = "Сообщение доставлено.";
            }
        }
        catch (OperationCanceledException) when (closing)
        {
        }
        catch (Exception error) when (error is IOException or SocketException or InvalidDataException
                                      or EncoderFallbackException or OperationCanceledException)
        {
            ErrorLog.Record($"Отправка сообщения TCP {peer.AddressLabel}", error);
            StatusText.Text = $"Не удалось доставить сообщение. Журнал: {ErrorLog.FilePath}";
        }
    }

    private void ShowMessage(ChatEntry entry)
    {
        messages.Add(entry);
        MessageList.ScrollIntoView(entry);
    }

    private async void CloseRequested(object? sender, CancelEventArgs args)
    {
        if (closeReady || node is null)
            return;

        args.Cancel = true;
        if (closing)
            return;

        closing = true;
        IsEnabled = false;
        try
        {
            await Task.WhenAll(node.StopAsync(), send);
        }
        catch (Exception error)
        {
            ErrorLog.Record("Завершение работы", error);
        }

        await Dispatcher.InvokeAsync(() =>
        {
            closeReady = true;
            Close();
        });
    }
}
