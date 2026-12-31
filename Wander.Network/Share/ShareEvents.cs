using System.Collections.Concurrent;
using System.Threading.Channels;
using Wander.Core.Share;

namespace Wander.Network.Share
{
    /// <summary>Who is listening now, and what they are told. Nothing is kept: a device that connects reads its list first.</summary>
    public class ShareEvents
    {
        private readonly ConcurrentDictionary<Channel<Offer>, string> _listeners = new();

        public bool IsListening(string device) => _listeners.Values.Contains(device);

        public Channel<Offer> Listen(string device)
        {
            // Bounded: a listener that stopped reading loses the oldest and catches up from its list
            var channel = Channel.CreateBounded<Offer>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
            _listeners[channel] = device;
            return channel;
        }

        public void Leave(Channel<Offer> channel) => _listeners.TryRemove(channel, out _);

        public void Tell(Offer offer)
        {
            foreach (var (channel, device) in _listeners)
                if (device == offer.From || device == offer.To) channel.Writer.TryWrite(offer);
        }
    }
}
