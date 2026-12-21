import {useEffect,useState} from "react";
import type {TiallaAccountState} from "../../../../../shared/llatia";
import {sidebarApi} from "../pages/chat-page-bridge";
import {AiUsagePanel} from "./AiUsagePanel";
const request=(action:string,payload:Record<string,unknown>={})=>window.llatia!.invoke<any>(action==="access"?"account.aiAccess":"account.aiBilling",action==="access"?{}:{action,payload});
export function DesktopAiUsage({inline=false,refreshKey}:{inline?:boolean;refreshKey?:boolean}){
 const [owner,setOwner]=useState("");
 useEffect(()=>{
  let gone=false;
  const accept=(s:TiallaAccountState)=>{if(!gone)setOwner(s.status==="signedIn"?s.profile?.uuid||"":"")};
  void window.llatia?.invoke<TiallaAccountState>("account.state").then(accept).catch(()=>{});
  const off=window.llatia?.onAccountChanged(accept);
  return()=>{gone=true;off?.()};
 },[]);
 useEffect(()=>{if(!refreshKey)window.dispatchEvent(new Event("latia:usage-changed"))},[refreshKey]);
 return <AiUsagePanel owner={owner} request={request} inline={inline} openExternal={url=>window.system?.openExternal(url)} onConfigureApi={()=>sidebarApi()?.openSettings("models")}/>;
}
