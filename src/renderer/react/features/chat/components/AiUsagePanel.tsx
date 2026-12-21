import {useEffect,useRef,useState} from "react";
import {createPortal} from "react-dom";
import "./AiUsagePanel.css";

type Offer={priceId:string;interval:"month"|"year";amount:number;firstAmount:number;currency:string};
export type AiUsage={plan:string;remaining:number;dailyLimit:number;hostedMonthlyRemaining:number;hostedMonthlyLimit?:number;credits?:number;creditsCapacity?:number;hostedAvailable?:boolean;resetsAt?:string;hostedResetsAt?:string;charging?:{text:number;voice:number};ai?:{offers:Offer[];canManage:boolean;cancelling:boolean;topupOffer?:{amount:number;credits:number;currency:string}}};
type Request=(action:string,payload?:Record<string,unknown>)=>Promise<any>;
export function stripeLink(value:unknown):string {
 const u=new URL(String(value));
 if(u.protocol!=="https:"||u.username||u.password||u.port||!["checkout.stripe.com","billing.stripe.com"].includes(u.hostname))throw Error("付款链接无效，请重试。");
 return u.href;
}
const money=(n:number,currency="usd")=>new Intl.NumberFormat("zh-CN",{style:"currency",currency:currency.toUpperCase()}).format(n/100);
const date=(s?:string)=>s?new Date(s).toLocaleString():"UTC 00:00";
export function AiUsagePanel({owner,request,openExternal,onConfigureApi,inline=false}:{owner:string;request:Request;openExternal:(url:string)=>Promise<unknown>|void;onConfigureApi:()=>void;inline?:boolean}){
 const [usage,setUsage]=useState<AiUsage|null>(null),[open,setOpen]=useState(false),[page,setPage]=useState(false),[busy,setBusy]=useState(false),[error,setError]=useState(""),[terms,setTerms]=useState<Array<{id:string;title:string;body:string;acceptedAt?:string}>>([]),[agree,setAgree]=useState(false),[offer,setOffer]=useState("");
 const anchor=useRef<HTMLDivElement>(null),panelRef=useRef<HTMLDivElement>(null),epoch=useRef(0);
 const [position,setPosition]=useState({right:16,bottom:80,maxHeight:500});
 function placePanel(){
  const r=anchor.current?.getBoundingClientRect();if(!r)return;
  const width=Math.min(360,window.innerWidth-32);
  const left=Math.max(16,Math.min(window.innerWidth-width-16,r.right-width));
  setPosition({right:window.innerWidth-left-width,bottom:window.innerHeight-r.top+12,maxHeight:Math.max(120,Math.min(650,r.top-24))});
 }
 useEffect(()=>{
  let gone=false;setUsage(null);setError("");setOpen(false);setPage(false);setBusy(false);setTerms([]);setAgree(false);
  const version=++epoch.current;
  async function refresh(){if(!owner)return;try{const u=await request("access");if(!gone&&version===epoch.current){setUsage(u||null);setError("");}}catch{if(!gone)setError("额度暂时无法更新，请重试");}}
  void refresh();
  const timer=setInterval(()=>{if(!document.hidden)void refresh()},30000);
  const focus=()=>void refresh();
  window.addEventListener("focus",focus);window.addEventListener("latia:usage-changed",focus);
  const visibility=()=>{if(!document.hidden)focus()};document.addEventListener("visibilitychange",visibility);
  return()=>{gone=true;++epoch.current;clearInterval(timer);window.removeEventListener("focus",focus);window.removeEventListener("latia:usage-changed",focus);document.removeEventListener("visibilitychange",visibility)};
 },[owner,request]);
 useEffect(()=>{
  if(!open)return;
  const outside=(e:PointerEvent)=>{if(!anchor.current?.contains(e.target as Node)&&!panelRef.current?.contains(e.target as Node)&&!busy)setOpen(false)};
  const key=(e:KeyboardEvent)=>{if(e.key==="Escape"&&!busy)setOpen(false)};
  placePanel();window.addEventListener("resize",placePanel);
  document.addEventListener("pointerdown",outside);document.addEventListener("keydown",key);
  return()=>{window.removeEventListener("resize",placePanel);document.removeEventListener("pointerdown",outside);document.removeEventListener("keydown",key)};
 },[open,busy]);
 const total=usage?.dailyLimit||0,remaining=usage?.remaining||0,credits=usage?.credits||0;
 const percent=total?Math.max(0,Math.min(100,Math.round(remaining/total*100))):0;
 const creditPercent=usage?.creditsCapacity?Math.max(0,Math.min(100,Math.round(credits/usage.creditsCapacity*100))):0;
 const exhausted=!!usage&&remaining+credits===0;
 const selected=usage?.ai?.offers?.find(o=>o.priceId===offer)||usage?.ai?.offers?.[0];
 async function plans(){
  setPage(true);setAgree(false);
  if(!terms.length){const version=epoch.current;setBusy(true);try{const result=await request("terms");if(version!==epoch.current)return;if(result.documents?.length!==3)throw Error("服务条款暂不可用");setTerms(result.documents);}catch(e){if(version===epoch.current)setError((e as Error).message)}finally{if(version===epoch.current)setBusy(false)}}
 }
 async function pay(action:"checkout"|"portal"|"topup"){
  if(busy)return;
  const version=epoch.current;setBusy(true);setError("");
  try{
   if(action!=="portal"){
    if(!agree||terms.length!==3)throw Error("请阅读并同意付款条款。");
    for(const doc of terms)if(!doc.acceptedAt){await request("consent",{documentId:doc.id});if(version!==epoch.current)return;}
   }
   const payload=action==="checkout"?{priceId:selected?.priceId,firstAmount:selected?.firstAmount,consent:"tialla-ai-subscription-v1"}:action==="topup"?{amount:usage?.ai?.topupOffer?.amount,credits:usage?.ai?.topupOffer?.credits,consent:"tialla-ai-credits-v1"}:{};
   const result=await request(action,payload);
   if(version!==epoch.current)return;
   await openExternal(stripeLink(result.url));
  }catch(e){if(version===epoch.current)setError((e as Error).message||"付款服务暂不可用");}
  finally{if(version===epoch.current)setBusy(false)}
 }
 const content=<>
  <header><strong>{page?"套餐与用量":"TIALLA AI 用量"}</strong>{!inline&&<button type="button" aria-label="关闭额度面板" disabled={busy} onClick={()=>setOpen(false)}>×</button>}</header>
  {!owner?<p>登录 TIALLA 账号后查看额度。</p>:!usage?<p role="status">{error||"正在读取额度…"}</p>:<>
   <p className="ai-usage-source">额度来源：{usage.plan==="subscription"?"TIALLA AI 订阅":"免费体验"}{usage.ai?.cancelling?" · 已取消续订":""}</p>
   <section><div><strong>每日共用额度</strong><span>剩余 {percent}%</span></div><progress max={Math.max(total,1)} value={remaining}/><div><small>重置：{date(usage.resetsAt)}</small></div></section>
   <section><div><strong>GPT / Claude 托管额度</strong><span>暂未开通</span></div><small>TIALLA 暂不提供托管调用，不消耗额度。你自己的 GPT 账号或 API 可继续使用。</small></section>
   <section><div><strong>额外额度余额</strong><span>剩余 {creditPercent}%</span></div><progress max={100} value={creditPercent}/><small>每日额度用完后扣除，不随每日重置清零。</small></section>
   <p className="ai-usage-rule">文本和语音共用额度；语音合成会额外消耗额度，分段合成按实际请求计费。重播已缓存语音不扣次。本地 AI、自备 API 或厂商账号的文本不扣 TIALLA 额度；如使用 TIALLA 语音，仍另扣语音次数。</p>
   {exhausted&&<p className="ai-usage-alert" role="alert">额度已用完。可以购买次数包、升级套餐，或使用自己的 API。不会自动购买或收费。</p>}
   {!page&&!inline?<div className="ai-usage-actions"><button type="button" onClick={()=>void plans()}>管理用量与套餐</button>{exhausted&&<button type="button" onClick={()=>{setOpen(false);onConfigureApi()}}>使用自己的 API</button>}</div>:<>
    <h3>TIALLA AI 订阅</h3>
    {usage.plan==="subscription"?<p>当前订阅已生效。额度包可补充每日用量，GPT / Claude 托管服务暂未开通。</p>:usage.ai?.offers?.length?<div className="ai-plan-options">{usage.ai.offers.map(o=><button type="button" disabled={busy} key={o.priceId} aria-pressed={o.priceId===selected?.priceId} onClick={()=>{setOffer(o.priceId);setAgree(false)}}><strong>{money(o.firstAmount,o.currency)} / {o.interval==="year"?"首年":"月"}</strong><small>以后 {money(o.amount,o.currency)} / {o.interval==="year"?"年":"月"}自动续费，可取消。</small></button>)}</div>:<p>套餐暂未开放购买，请稍后刷新。</p>}
    <h3>按需购买额度</h3><p>{usage.ai?.topupOffer?money(usage.ai.topupOffer.amount,usage.ai.topupOffer.currency)+" / 标准额度包 · 一次性付款，不自动续费。":"次数包暂未开放购买。"}</p>
    {(!terms.length)?<button type="button" disabled={busy} onClick={()=>void plans()}>查看付款条款</button>:<><p>AI 用量规则：每日额度在 UTC 00:00 重置；次数包不随每日重置清零，不自动续费。退款或争议中的订单余量会暂停使用。购买次数包不开放尚未开通的托管模型服务。</p><div className="ai-usage-terms">{terms.map(t=><details key={t.id}><summary>{t.title}</summary><pre>{t.body}</pre></details>)}</div><label className="ai-usage-agree"><input type="checkbox" checked={agree} disabled={busy} onChange={e=>setAgree(e.target.checked)}/>我已阅读服务条款、隐私政策和退款政策，并同意上述价格及所选套餐的续费规则。</label></>}
    <div className="ai-usage-actions">
     {usage.plan!=="subscription"&&selected&&<button type="button" disabled={busy||!agree} onClick={()=>void pay("checkout")}>升级套餐 · Stripe 付款</button>}
     {usage.ai?.topupOffer&&<button type="button" disabled={busy||!agree} onClick={()=>void pay("topup")}>购买额度包 · Stripe 付款</button>}
     {usage.ai?.canManage&&<button type="button" disabled={busy} onClick={()=>void pay("portal")}>管理订阅、账单和取消续费</button>}
     <button type="button" disabled={busy} onClick={()=>{setOpen(false);onConfigureApi()}}>使用自己的 API / 厂商账号</button>
    </div>
    <small>支付返回后会重新查询服务器。仅打开付款页不会扣款；到账以服务器确认的付款结果为准。</small>
   </>}
  </>}
  {usage&&error&&<p role="alert" className="ai-usage-alert">{error} · 上面是最近一次查询的数据。</p>}
 </>;
 return <div className={"ai-usage"+(inline?" ai-usage-inline":"")} ref={anchor}>
  {inline?<div className="ai-usage-content">{content}</div>:<>
   <button type="button" className={"ai-usage-trigger"+(exhausted?" is-empty":"")} aria-label="TIALLA AI 额度与套餐" aria-expanded={open} onClick={()=>{placePanel();setOpen(!open);setPage(false)}} title="TIALLA AI 额度与套餐"><svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="12" cy="12" r="9" opacity=".2"/><circle cx="12" cy="12" r="9" pathLength="100" strokeDasharray={percent+" 100"} transform="rotate(-90 12 12)"/></svg><span>{owner?(usage?(remaining>0?percent+"%":credits>0?"额外 "+creditPercent+"%":"0%"):"额度"):"TIALLA AI"}</span></button>
   {open&&createPortal(<div ref={panelRef} style={position} className="ai-usage ai-usage-panel ai-usage-content" role="dialog" aria-label="TIALLA AI 额度与套餐">{content}</div>,document.body)}
  </>}
 </div>;
}
