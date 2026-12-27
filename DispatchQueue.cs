using System.Threading.Channels;

namespace TomatoApi;

public sealed class DispatchQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    public ValueTask EnqueueAsync(Guid orderId, CancellationToken ct = default) =>
        _channel.Writer.WriteAsync(orderId, ct);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct = default) =>
        _channel.Reader.ReadAllAsync(ct);
}
