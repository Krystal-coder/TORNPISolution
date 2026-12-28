using Microsoft.Extensions.DependencyInjection;
using TestNs;

var sc = new ServiceCollection();
sc.AddSingleton<IService, Service>();
sc.AddTransient<Vm>();
var sp = sc.BuildServiceProvider();
var vm = sp.GetRequiredService<Vm>();
Console.WriteLine("S is null? " + (vm.S == null));
