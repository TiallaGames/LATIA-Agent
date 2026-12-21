// @vitest-environment jsdom
import React, {act} from "react";
import {createRoot, type Root} from "react-dom/client";
import {beforeEach, afterEach, expect, it, vi} from "vitest";
import {SessionControls, ThinkingPicker} from "./SessionControls";

let root:Root, host:HTMLDivElement;
beforeEach(()=>{
 (globalThis as any).IS_REACT_ACT_ENVIRONMENT=true;
 host=document.createElement("div");document.body.append(host);root=createRoot(host);
});
afterEach(async()=>{await act(async()=>root.unmount());host.remove();vi.restoreAllMocks();});
async function click(selector:string){await act(async()=>host.querySelector<HTMLElement>(selector)!.click());}
it("使用应用内推理面板，选中后提交并关闭，支持点击外部关闭",async()=>{
 const change=vi.fn();
 await act(async()=>root.render(<ThinkingPicker ariaLabel="推理" value="low" options={["off","low","high","xhigh"]} onChange={change}/>));
 expect(host.querySelector("select")).toBeNull();
 await click('[aria-label="推理"]');
 expect(host.querySelector('[role="dialog"]')).not.toBeNull();
 expect(host.querySelector('[aria-checked="true"]')?.textContent).toBe("low");
 await click('[role="radio"]:nth-child(3)');
 expect(change).toHaveBeenCalledWith("high");
 expect(host.querySelector('[role="dialog"]')).toBeNull();
 await click('[aria-label="推理"]');
 await act(async()=>document.body.dispatchEvent(new Event("pointerdown",{bubbles:true})));
 expect(host.querySelector('[role="dialog"]')).toBeNull();
});
it("切换会话后忽略旧会话保存结果并关闭已打开面板",async()=>{
 let resolve!:(v:any)=>void;
 const pending=new Promise<any>(r=>resolve=r);
 const first=vi.fn().mockImplementation((p:any)=>Object.keys(p).length?pending:Promise.resolve({controls:{permission:"inherit",effort:"low",efforts:["low","high"],model:"A"}}));
 const second=vi.fn().mockResolvedValue({controls:{permission:"read-only",effort:"high",efforts:["low","high"],model:"B"}});
 await act(async()=>root.render(<SessionControls session="A" call={first}/>));
 await click('[aria-label="会话推理强度"]');await click('[role="radio"]:nth-child(2)');
 await act(async()=>root.render(<SessionControls session="B" call={second}/>));
 await act(async()=>resolve({controls:{permission:"full_access",effort:"low",efforts:["low","high"],model:"A"}}));
 expect(host.textContent).toContain("只读");expect(host.textContent).toContain("high");
 expect(host.querySelector('[role="dialog"]')).toBeNull();
 expect(host.querySelector<HTMLButtonElement>('[aria-label="会话推理强度"]')?.disabled).toBe(false);
});
