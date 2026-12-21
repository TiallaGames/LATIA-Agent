// @vitest-environment jsdom
import React, { act } from "react";
import { createRoot } from "react-dom/client";
import { afterEach, expect, it, vi } from "vitest";
import { VoiceModeSwitch } from "./VoiceModeSwitch";
const notices=vi.hoisted(()=>({warning:vi.fn(),error:vi.fn()}));
vi.mock('antd',()=>({Tooltip:({children}:any)=>children,message:notices}));
vi.mock('../i18n',()=>({useTranslation:()=>({t:(key:string)=>key})}));
afterEach(()=>{vi.restoreAllMocks();vi.clearAllMocks();});
it('syncs both switches, persists off without disabling manual TTS, and warns only for realtime',async()=>{
 (globalThis as any).IS_REACT_ACT_ENVIRONMENT=true;
 let settings={ttsVoiceMode:'delayed',ttsAutoRead:true,ttsEngine:'tialla'};
 const listeners=new Set<()=>void>();
 const save=vi.fn(async(patch:any)=>{settings={...settings,...patch};listeners.forEach(f=>f());});
 (window as any).tts={loadSettings:async()=>settings,saveSettings:save,onVoiceModeChanged:(f:()=>void)=>{listeners.add(f);return()=>listeners.delete(f);}};
 const host=document.createElement('div');const root=createRoot(host);
 await act(async()=>{root.render(<><VoiceModeSwitch/><VoiceModeSwitch/></>);});
 const button=(n:number,mode:string)=>host.querySelectorAll<HTMLButtonElement>(`button[aria-label="voiceMode.${mode}"]`)[n];
 expect(button(1,'delayed').getAttribute('aria-pressed')).toBe('true');
 await act(async()=>{button(0,'off').click();});
 expect(save).toHaveBeenCalledWith({ttsVoiceMode:'off',ttsAutoRead:false});
 expect(settings.ttsEngine).toBe('tialla');expect(button(1,'off').getAttribute('aria-pressed')).toBe('true');
 await act(async()=>{button(1,'realtime').click();});
 expect(notices.warning).toHaveBeenCalledTimes(1);
 expect(button(0,'realtime').getAttribute('aria-pressed')).toBe('true');
 await act(async()=>root.unmount());expect(listeners.size).toBe(0);
});
it('keeps the saved mode when writing fails',async()=>{
 (globalThis as any).IS_REACT_ACT_ENVIRONMENT=true;
 (window as any).tts={loadSettings:async()=>({ttsVoiceMode:'delayed',ttsAutoRead:true}),saveSettings:async()=>{throw Error('failed');}};
 const host=document.createElement('div');const root=createRoot(host);
 await act(async()=>root.render(<VoiceModeSwitch/>));
 await act(async()=>host.querySelector<HTMLButtonElement>('button[aria-label="voiceMode.off"]')!.click());
 expect(host.querySelector('button[aria-label="voiceMode.delayed"]')!.getAttribute('aria-pressed')).toBe('true');
 expect(notices.error).toHaveBeenCalledTimes(1);await act(async()=>root.unmount());
});
