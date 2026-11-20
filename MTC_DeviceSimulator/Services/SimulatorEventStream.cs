using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace MTC_DeviceSimulator.Services;

public sealed class SimulatorEventStream
{
    private readonly ConcurrentDictionary<Guid, HttpResponse> _clients = new();

    public void AddClient(Guid clientId, HttpResponse response)
    {
        _clients.TryAdd(clientId, response);
    }

    public void RemoveClient(Guid clientId)
    {
        _clients.TryRemove(clientId, out _);
    }

    public async Task BroadcastAsync(string eventName, object data, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(data);
        var message = $"event: {eventName}\ndata: {json}\n\n";
        var bytes = System.Text.Encoding.UTF8.GetBytes(message);

        foreach (var (id, client) in _clients)
        {
            try
            {
                await client.Body.WriteAsync(bytes, cancellationToken);
                await client.Body.FlushAsync(cancellationToken);
            }
            catch
            {
                _clients.TryRemove(id, out _);
            }
        }
    }
}
