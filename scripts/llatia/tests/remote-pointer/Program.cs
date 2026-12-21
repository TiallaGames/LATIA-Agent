using ShadowDesk;
using System.Runtime.InteropServices;
static void Check(bool ok){if(!ok)throw new Exception("Remote pointer contract failed");}
var area=new RemotePointer.Bounds(-3840,0,3840,2160);
Check(RemotePointer.Map(area,3840,2160,0,0)==(-3840,0));
Check(RemotePointer.Map(area,3840,2160,1,1)==(-1,2159));
Check(RemotePointer.Map(area,3840,2160,.5,.5)==(-1920,1080));
foreach(var p in new[]{(double.NaN,0d),(0d,double.PositiveInfinity),(-.1,0d),(0d,1.1)}){
 try{RemotePointer.Map(area,3840,2160,p.Item1,p.Item2);throw new Exception("Accepted invalid point");}catch(ArgumentOutOfRangeException){}
}
try{RemotePointer.Map(area,1920,1080,.5,.5);throw new Exception("Accepted stale dimensions");}catch(InvalidOperationException){}
Check(Marshal.SizeOf<RemotePointer.Input>()==(IntPtr.Size==8?40:28));
Console.WriteLine("Physical bounds, mixed display origins, stale-frame refusal and INPUT ABI: passed");

var calls=new List<RemotePointer.Input[]>();
RemotePointer.Deliver(false, inputs=>{calls.Add(inputs);return (uint)inputs.Length;});
Check(calls.Count==1 && calls[0][0].Mouse.Flags==2 && calls[0][1].Mouse.Flags==4);
calls.Clear();
try{RemotePointer.Deliver(true, inputs=>{calls.Add(inputs);return 0;});throw new Exception("Accepted rejected input");}catch(System.ComponentModel.Win32Exception){}
Check(calls.Count==1 && calls[0][0].Mouse.Flags==8 && calls[0][1].Mouse.Flags==16);
calls.Clear();
try{RemotePointer.Deliver(false, inputs=>{calls.Add(inputs);return 1;});throw new Exception("Accepted partial input");}catch(System.ComponentModel.Win32Exception){}
Check(calls.Count==2 && calls[1].Length==1 && calls[1][0].Mouse.Flags==4);
Console.WriteLine("Native input success, refusal, right button and partial-write release: passed");
