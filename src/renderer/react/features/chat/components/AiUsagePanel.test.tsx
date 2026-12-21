// @vitest-environment jsdom
import React,{act} from "react";
import {createRoot,type Root} from "react-dom/client";
import {afterEach,beforeEach,expect,it,vi} from "vitest";
import {AiUsagePanel,stripeLink} from "./AiUsagePanel";
let root:Root,host:HTMLDivElement;
beforeEach(()=>{(globalThis as any).IS_REACT_ACT_ENVIRONMENT=true;host=document.createElement("div");document.body.append(host);root=createRoot(host)});
afterEach(async()=>{await act(async()=>root.unmount());host.remove();vi.restoreAllMocks()});
const usage={plan:"preview",remaining:0,dailyLimit:5,credits:0,hostedMonthlyRemaining:0,charging:{text:1,voice:1},ai:{offers:[{priceId:"price_month",interval:"month",amount:400,firstAmount:400,currency:"usd"}],canManage:false,cancelling:false,topupOffer:{amount:200,credits:100,currency:"usd"}}};
async function click(text:string){const b=Array.from(document.querySelectorAll("button")).find(b=>b.textContent?.includes(text))!;expect(b).toBeDefined();await act(async()=>b.click())}
it("耗尽时给出购买和自备API入口，确认条款前不创建付款",async()=>{
 const browser=vi.fn(),api=vi.fn();
 const request=vi.fn(async(action:string)=>action==="access"?usage:action==="terms"?{documents:[1,2,3].map(n=>({id:String(n),title:"条款"+n,body:"正文"}))}:action==="topup"?{url:"https://checkout.stripe.com/c/pay/test"}:{});
 await act(async()=>root.render(<form onSubmit={e=>{e.preventDefault();throw Error("不应提交外层表单")}}><AiUsagePanel owner="A" request={request} openExternal={browser} onConfigureApi={api}/></form>));
 await click("0%");expect(document.body.textContent).toContain("额度已用完");expect(document.body.textContent).toContain("语音合成会额外消耗");expect(document.body.textContent).toContain("暂未开通");expect(document.body.textContent).not.toContain("0 / 5");
 await click("管理用量与套餐");
 const buy=Array.from(document.querySelectorAll("button")).find(b=>b.textContent?.includes("购买额度包"))!;
 expect(buy.disabled).toBe(true);expect(browser).not.toHaveBeenCalled();
 const agree=document.querySelector<HTMLInputElement>('input[type="checkbox"]')!;
 await act(async()=>agree.click());await click("购买额度包");
 expect(request.mock.calls.filter(c=>c[0]==="consent")).toHaveLength(3);
 expect(request).toHaveBeenCalledWith("topup",{amount:200,credits:100,consent:"tialla-ai-credits-v1"});
 expect(browser).toHaveBeenCalledWith("https://checkout.stripe.com/c/pay/test");
 await click("使用自己的 API");expect(api).toHaveBeenCalledOnce();
});
it("查询失败不伪造零余额，切换账户后旧请求不覆盖新账户",async()=>{
 let complete!:(v:any)=>void;
 const request=vi.fn().mockReturnValueOnce(new Promise(r=>complete=r)).mockRejectedValueOnce(new Error("offline"));
 await act(async()=>root.render(<AiUsagePanel inline owner="A" request={request} openExternal={()=>{}} onConfigureApi={()=>{}}/>));
 await act(async()=>root.render(<AiUsagePanel inline owner="B" request={request} openExternal={()=>{}} onConfigureApi={()=>{}}/>));
 await act(async()=>complete(usage));
 expect(document.body.textContent).toContain("额度暂时无法更新");expect(document.body.textContent).not.toContain("额度已用完");
});
it("付款跳转仅接受Stripe的HTTPS地址",()=>{
 expect(stripeLink("https://billing.stripe.com/p/session/test")).toContain("billing.stripe.com");
 for(const s of ["http://checkout.stripe.com/a","https://checkout.stripe.com.evil.invalid/a","https://evil@checkout.stripe.com/a","javascript:alert(1)"])expect(()=>stripeLink(s)).toThrow();
});
