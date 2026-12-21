using LLATIA.Core.Ai;
using LLATIA.Agent.Providers;
using LLATIA.Services.Agent;
foreach(var effort in new[]{ReasoningEffort.Low,ReasoningEffort.High,ReasoningEffort.XHigh}){
 var request=new ModelChatRequest{Model="qwen4",Messages=[new ModelMessage("user","test")],Reasoning=new ReasoningConfiguration(true,effort)};
 var mapped=LocalAiEngineAdapter.MapRequest(request,true);
 if(mapped.Reasoning?.Effort!=effort.ToString().ToLowerInvariant())throw new Exception("Reasoning effort lost during adapter mapping");
}
var disabled=LocalAiEngineAdapter.MapRequest(new ModelChatRequest{Model="qwen4",Messages=[new ModelMessage("user","test")],Reasoning=ReasoningConfiguration.Disabled},true);
if(disabled.Reasoning?.Enabled!=false)throw new Exception("Disabled reasoning lost");
Console.WriteLine("PASS Qwen low/high/xhigh and disabled pass through native adapter");
