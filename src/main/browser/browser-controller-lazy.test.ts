import { expect, it, vi } from "vitest";
import { BrowserPanelController } from "./browser-panel-controller";
const mocks=vi.hoisted(()=>({restore:vi.fn(async()=>null),save:vi.fn(async()=>{}),session:vi.fn()}));
vi.mock("electron",()=>({app:{},Menu:{},session:{fromPartition:mocks.session},WebContentsView:class{}}));
vi.mock("./browser-session-persistence",()=>({BrowserSessionPersistence:class{restore=mocks.restore;save=mocks.save;}}));
vi.mock("../protocols/bootstrap",()=>({getLearnExamPageSession:vi.fn()}));
it("constructing and closing an unused browser does not restore or save secrets",async()=>{
 const c=new BrowserPanelController(()=>null,()=>{},()=>{});
 await c.persistSessionForShutdown();
 expect(mocks.restore).not.toHaveBeenCalled();expect(mocks.save).not.toHaveBeenCalled();expect(mocks.session).not.toHaveBeenCalled();
 await Promise.all([c.ready(),c.ready()]);
 expect(mocks.restore).toHaveBeenCalledOnce();expect(mocks.session).not.toHaveBeenCalled();c.dispose();
});
