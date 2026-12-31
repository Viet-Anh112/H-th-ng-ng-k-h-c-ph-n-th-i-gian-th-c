using System.Collections.Concurrent;
using System.Threading.Channels;
using CapacityService.Grpc;

namespace CapacityService.Services;

/// <summary>
/// Phân phối sự kiện thay đổi chỗ trống theo thời gian thực tới các gRPC Server Streaming client.
/// </summary>
public sealed class SeatChangeBroadcaster
{
    private readonly ConcurrentDictionary<Guid, Channel<SeatChangedReply>> _subscribers = new();

    public (Guid Id, ChannelReader<SeatChangedReply> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<SeatChangedReply>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public void Publish(SeatChangedReply update)
    {
        foreach (var (_, channel) in _subscribers)
        {
            channel.Writer.TryWrite(update);
        }
    }
}
