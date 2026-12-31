using Wander.Network;
using Wander.Network.Share;

if (ShareCommands.Is(args)) return await ShareCommands.RunAsync(args);

// "share": Share alone. Otherwise folder sync, and Share beside it where a machine is set up for it.
var alone = args is ["share", ..];
var rest = alone ? args[1..] : args;

var share = await ShareHost.BuildAsync(rest);
if (alone && share == null)
{
    Console.Error.WriteLine($"This machine is not set up for Share: set Wander:Share:Hub or Wander:Share:Receive in {ShareHost.MachineSettings}");
    return 2;
}

var hosts = new List<IHost>();
if (share != null) hosts.Add(share);
if (!alone) hosts.Add(WanderHost.Build(rest));
await Task.WhenAll(hosts.Select(h => h.RunAsync()));
return 0;
