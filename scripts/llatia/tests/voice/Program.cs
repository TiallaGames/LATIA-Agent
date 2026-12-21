using System.Net;
using System.Text;
using System.Text.Json;
using LLATIA.Core.Ai;
using LLATIA.Services.Agent;
static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
async Task Run(string mode, byte marker)
{
 using var scope = TiallaReplyAudio.Begin(mode);
 using var http = new HttpClient(new Handler(mode, marker));
 var engine = new TiallaAiEngine(null,http,"qwen4","synthetic-test-token");
 var text="";
 await foreach(var piece in engine.InferStreamAsync(AiChatRequest.FromUser("test"))) text+=piece;
 Check(text=="hello","text mismatch");
 var audio=scope.Take();
 if(mode=="off") Check(audio is null,"disabled audio was stored");
 else {
  var json=JsonSerializer.SerializeToElement(audio);
  Check(Convert.FromBase64String(json.GetProperty("audioBase64").GetString()!)[0]==marker,"cross-run audio leak");
 }
}
await Task.WhenAll(Run("delayed",1),Run("realtime",2),Run("off",3));
Check(TiallaReplyAudio.Mode=="off" && TiallaReplyAudio.Take() is null,"scope leaked after run");
Console.WriteLine("Three voice modes, concurrent isolation and scope disposal: passed");
byte[] Wave(byte marker) {
 var b=new byte[46]; Encoding.ASCII.GetBytes("RIFF").CopyTo(b,0); BitConverter.GetBytes(38).CopyTo(b,4);
 Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(b,8); BitConverter.GetBytes(16).CopyTo(b,16);
 BitConverter.GetBytes((short)1).CopyTo(b,20); BitConverter.GetBytes((short)1).CopyTo(b,22);
 BitConverter.GetBytes(16000).CopyTo(b,24); BitConverter.GetBytes(32000).CopyTo(b,28);
 BitConverter.GetBytes((short)2).CopyTo(b,32); BitConverter.GetBytes((short)16).CopyTo(b,34);
 Encoding.ASCII.GetBytes("data").CopyTo(b,36); BitConverter.GetBytes(2).CopyTo(b,40);b[44]=marker;return b;
}
var notifications=new List<JsonElement>();
using(var scope=TiallaReplyAudio.Begin("realtime",clip=>notifications.Add(JsonSerializer.SerializeToElement(clip)))) {
 var a=Wave(7); var b=Wave(9);
 scope.Segment(a[..20],0,false,"第一句。");Check(notifications.Count==0,"partial WAV escaped");
 scope.Segment(a[20..],0,true,"第一句。");Check(notifications.Count==1,"first sentence held");
 scope.Segment(b,1,true,"第二句。");
 var joined=Convert.FromBase64String(JsonSerializer.SerializeToElement(scope.Take()).GetProperty("audioBase64").GetString()!);
 Check(joined.Length==48 && joined[44]==7 && joined[46]==9,"RIFF containers concatenated instead of PCM");
 try { scope.Segment(b,1,true,"duplicate");throw new Exception("duplicate accepted"); } catch(IOException) {}
 TiallaReplyAudio.Store(null); // A model retry/tool round starts a new transport stream in the same turn.
 scope.Segment(Wave(11),0,true,"第三句。");
 Check(notifications[^1].GetProperty("segment").GetInt32()==2,"cross-inference clip numbering restarted");
}
try { ReplyWave.Join([Wave(1),new byte[3]]);throw new Exception("corrupt clip accepted"); } catch(IOException) {}
Console.WriteLine("Early segment callback, partial-frame assembly, PCM replay join and duplicate refusal: passed");
var wire = new StringBuilder();
wire.Append("data: {\"choices\":[{\"delta\":{\"content\":\"first\"},\"finish_reason\":null}]}\n\n");
var sample=Wave(5);
foreach(var part in new[]{sample[..21],sample[21..]}) {
 var frame=JsonSerializer.Serialize(new { choices=Array.Empty<object>(), audio=new {data=Convert.ToBase64String(part),segment=0,last=part.Length==sample.Length-21,text="first",format="wav"}});
 wire.Append("data: ").Append(frame).Append("\n\n");
}
// The client also accepts a clean HTTP stream close without a DONE marker.
var delivered=0;
using(var scope=TiallaReplyAudio.Begin("realtime",_=>delivered++))
using(var http=new HttpClient(new StreamHandler(wire.ToString()))) {
 var engine=new TiallaAiEngine(null,http,"qwen4","synthetic");var text="";
 await foreach(var piece in engine.InferStreamAsync(AiChatRequest.FromUser("test")))text+=piece;
 Check(text=="first" && delivered==1,"SSE segment decode failed");
 Check(JsonSerializer.SerializeToElement(scope.Take()).GetProperty("streamed").GetBoolean(),"stream replay metadata missing");
}
Console.WriteLine("SSE clip reassembly and clean stream-close completion: passed");
foreach (var (message, expected) in new[] {
    ("Unsupported model or request options.", "UNSUPPORTED_OPTIONS"),
    ("Invalid top_p.", "INVALID_TOP_P"),
    ("private-test-body-must-not-escape", (string?)null),
    (new string('x', 8000), (string?)null),
}) {
    using var http = new HttpClient(new RejectedHandler(message));
    var engine = new TiallaAiEngine(null, http, "qwen4", "synthetic-secret");
    try {
        await foreach (var _ in engine.InferStreamAsync(AiChatRequest.FromUser("test"))) { }
        throw new Exception("HTTP rejection accepted");
    } catch (HttpRequestException error) {
        Check(error.StatusCode == HttpStatusCode.BadRequest, "upstream status lost");
        Check((string?)error.Data["relayValidation"] == expected, "validation classification changed");
        Check(!error.Message.Contains("private-test-body") && !error.Message.Contains("synthetic-secret"), "upstream data leaked into diagnostic");
    }
}
Console.WriteLine("Bounded relay validation categories, HTTP status and private-body isolation: passed");
class Handler(string mode, byte marker):HttpMessageHandler
{
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
 {
  var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
  if(body.RootElement.GetProperty("voice_mode").GetString()!=mode)throw new Exception("wrong request mode");
  await Task.Delay(marker*10,ct);
  var clip=Convert.ToBase64String([marker]);
  var frame="data: {\"choices\":[{\"delta\":{\"content\":\"hello\"},\"finish_reason\":null}]}\n\n";
  frame+=$"data: {{\"choices\":[],\"audio\":{{\"format\":\"wav\",\"data\":\"{clip}\"}}}}\n\n";
  frame+="data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
  return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(frame,Encoding.UTF8,"text/event-stream")};
 }
}

class StreamHandler(string frames):HttpMessageHandler {
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(frames,Encoding.UTF8,"text/event-stream")});
}

class RejectedHandler(string message) : HttpMessageHandler {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(JsonSerializer.Serialize(new { error = new { message } }), Encoding.UTF8, "application/json") });
}
