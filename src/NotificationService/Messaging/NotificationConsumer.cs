using System.Text.Json;
using Contracts;
using Microsoft.AspNetCore.SignalR;
using NotificationService.Hubs;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace NotificationService.Messaging;

public class NotificationConsumer : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHubContext<SeatsHub> _hub;
    private readonly IConfiguration _config;
    private readonly ILogger<NotificationConsumer> _logger;

    public NotificationConsumer(IHubContext<SeatsHub> hub, IConfiguration config,
        ILogger<NotificationConsumer> logger)
    {
        _hub = hub;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var section = _config.GetSection("RabbitMq");
        var exchange = section["Exchange"] ?? "registration.events";
        var queue = section["Queue"] ?? "notification.queue";

        var factory = new ConnectionFactory
        {
            HostName = section["Host"] ?? "localhost",
            Port = int.Parse(section["Port"] ?? "5672"),
            UserName = section["User"] ?? "guest",
            Password = section["Password"] ?? "guest",
            AutomaticRecoveryEnabled = true,
            DispatchConsumersAsync = true   // bắt buộc khi dùng AsyncEventingBasicConsumer
        };

        IConnection? connection = null;
        while (connection is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                connection = factory.CreateConnection("notification-service");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Chưa kết nối được RabbitMQ ({Msg}), thử lại sau 5 giây", ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (connection is null) return;

        var channel = connection.CreateModel();
        channel.ExchangeDeclare(exchange, ExchangeType.Fanout, durable: true);
        channel.QueueDeclare(queue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(queue, exchange, routingKey: "");
        channel.BasicQos(0, 10, false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.Received += async (_, ea) =>
        {
            try
            {
                var evt = JsonSerializer.Deserialize<RegistrationEvent>(ea.Body.Span, JsonOptions)
                          ?? throw new InvalidOperationException("Payload rỗng");

                await _hub.Clients.Group($"course-{evt.CourseId}").SendAsync("SeatsChanged", new
                {
                    courseId = evt.CourseId,
                    remainingSeats = evt.RemainingSeats,
                    eventType = evt.EventType,
                    occurredAt = evt.OccurredAt
                });

                channel.BasicAck(ea.DeliveryTag, false);
                _logger.LogInformation("Đã đẩy SignalR: lớp {Course} còn {Seats} chỗ",
                    evt.CourseId, evt.RemainingSeats);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Không xử lý được tin nhắn");
                channel.BasicNack(ea.DeliveryTag, false, requeue: false);
            }
        };

        channel.BasicConsume(queue, autoAck: false, consumer);
        _logger.LogInformation("Notification đang lắng nghe queue {Queue}", queue);

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }

        channel.Dispose();
        connection.Dispose();
    }
}
