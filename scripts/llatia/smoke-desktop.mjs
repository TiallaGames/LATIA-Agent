import { _electron as electron } from "playwright";
import { mkdtemp, mkdir, writeFile, appendFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { createRequire } from "node:module";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
await mkdir(path.join(root, ".artifacts"), { recursive: true });
const data = await mkdtemp(path.join(root, ".artifacts", "desktop-smoke-"));
const { CURRENT_DISCLAIMER_VERSION } = createRequire(import.meta.url)(path.join(root, "dist/main/shared/disclaimer.js"));
await writeFile(path.join(data, "app-settings.json"), JSON.stringify({ disclaimerAcceptedVersion: CURRENT_DISCLAIMER_VERSION, petVisible: true, launchAtLogin: false }));
const model = createServer(async (request, response) => {
  let raw = ""; for await (const chunk of request) raw += chunk;
  if (request.url.endsWith("/models")) { response.setHeader("Content-Type", "application/json"); response.end(JSON.stringify({ data: [{ id: "desktop-fixture" }] })); return; }
  const input = JSON.parse(raw);
  const message = { role: "assistant", content: "Native desktop connected." };
  const base = { id: "desktop-fixture", model: "desktop-fixture", created: Math.floor(Date.now() / 1000) };
  if (input.stream) {
    response.setHeader("Content-Type", "text/event-stream");
    response.write(`data: ${JSON.stringify({ ...base, object: "chat.completion.chunk", choices: [{ index: 0, delta: message, finish_reason: null }] })}\n\n`);
    response.write(`data: ${JSON.stringify({ ...base, object: "chat.completion.chunk", choices: [{ index: 0, delta: {}, finish_reason: "stop" }], usage: { prompt_tokens: 20, completion_tokens: 5, total_tokens: 25 } })}\n\n`);
    response.end("data: [DONE]\n\n");
  } else { response.setHeader("Content-Type", "application/json"); response.end(JSON.stringify({ ...base, object: "chat.completion", choices: [{ index: 0, message, finish_reason: "stop" }], usage: { prompt_tokens: 20, completion_tokens: 5, total_tokens: 25 } })); }
});
await new Promise(resolve => model.listen(0, "127.0.0.1", resolve));
const environment = { ...process.env, LLATIA_AGENT_PROFILE: "default", LLATIA_USER_DATA_DIR: data, LLATIA_AGENT_HOME: path.join(data, "agent"), LLATIA_DATA_ROOT: path.join(data, "storage") };
delete environment.ELECTRON_RUN_AS_NODE;
const packagedExecutable = process.env.LLATIA_SMOKE_EXECUTABLE;
const args = ['--disable-gpu', '--disable-backgrounding-occluded-windows', ...(packagedExecutable ? [] : [root])];
let application = await electron.launch({ executablePath: packagedExecutable, args, cwd: root, env: environment, timeout: 45000 });
application.process().stdout?.on("data", chunk => { void appendFile(path.join(data, "main.log"), chunk); });
application.process().stderr?.on("data", chunk => { void appendFile(path.join(data, "main.log"), chunk); });
const errors = [];
application.on("window", window => window.on("pageerror", error => errors.push(error.message)));
let main;
try {
  await application.firstWindow({ timeout: 30000 });
  for (let i = 0; i < 120; i++) {
    for (const window of application.windows()) {
      const url = window.url();
      if (url.includes("/renderer/react/index.html")) main = window;
    }
    if (main) break;
    await new Promise(resolve => setTimeout(resolve, 250));
  }
  await writeFile(path.join(data, "windows.json"), JSON.stringify(await Promise.all(application.windows().map(async window => ({ url: window.url(), text: (await window.locator("body").innerText()).slice(0, 3000) }))), null, 2));
  if (!main) throw new Error(`Main window missing. Details: ${data}`);
  main.setDefaultTimeout(30000);
  await main.waitForFunction(() => Boolean(window.settings && window.llatia), { timeout: 45000 });
  await (await application.browserWindow(main)).evaluate(window => window.show());
  await main.waitForFunction(async () => {
    try { await window.llatia.connect(); return true; } catch { return false; }
  }, undefined, { timeout: 90000 });
  const buttons = await main.getByRole("button").allTextContents();
  await writeFile(path.join(data, "buttons.json"), JSON.stringify(buttons, null, 2));
  if (!(await main.getByRole("button", { name: "LATIA Agent", exact: true }).isVisible())) {
    const settings = main.getByRole("button", { name: /设置|Settings/ }).first();
    await settings.click({ timeout: 15000 });
  }
  await main.getByRole("button", { name: "LATIA Agent", exact: true }).click();
  await main.getByRole("heading", { name: "LATIA Agent", exact: true }).waitFor();
  await main.getByText("使用 LATIA Agent", { exact: true }).waitFor({ timeout: 45000 });
  await main.screenshot({ path: path.join(data, "agent.png"), fullPage: true });
  for (const title of ["本地 AI", "Agent 上下文与记忆", "TIALLA 账号"]) {
    await main.getByRole("button", { name: title, exact: true }).click();
    await main.getByRole("heading", { name: title, exact: true }).waitFor();
    await main.waitForFunction(() => !document.querySelector(".llatia-settings-panel .ant-spin"));
    assert.equal(await main.locator(".llatia-settings-panel .ant-alert-error").count(), 0, `${title} must load without backend errors`);
    await main.screenshot({ path: path.join(data, `${title}.png`), fullPage: true });
  }
  const overflow = await main.evaluate(() => document.documentElement.scrollWidth > window.innerWidth + 1);
  assert.equal(overflow, false, "Settings must fit the window width");
  await main.setViewportSize({ width: 1000, height: 720 });
  await main.waitForFunction(() => window.innerWidth <= 1001);
  await main.getByRole("button", { name: "LATIA Agent", exact: true }).click();
  await main.getByRole("heading", { name: "LATIA Agent", exact: true }).waitFor();
  assert.equal(await main.evaluate(() => document.documentElement.scrollWidth > window.innerWidth + 1), false, "Settings must fit a small window");
  await main.screenshot({ path: path.join(data, "agent-small.png"), fullPage: true });
  await main.getByText("Agent 高级设置", { exact: true }).click();
  await main.getByRole("combobox", { name: "Agent 设置分类", exact: true }).click();
  for (let index = 0; index < 20 && !(await main.locator(".ant-select-item-option").filter({ hasText: /^Advanced$/ }).count()); index++) {
    await main.getByRole("combobox", { name: "Agent 设置分类", exact: true }).press("ArrowDown");
  }
  await main.locator(".ant-select-item-option").filter({ hasText: /^Advanced$/ }).click();
  const skillInterval = main.getByRole("spinbutton", { name: "Skill maintenance interval", exact: true });
  await skillInterval.fill("0");
  await main.locator(".cy-settings-row").filter({ has: skillInterval }).getByRole("button", { name: /^保\s*存$/ }).click();
  await main.getByText("已保存", { exact: true }).waitFor();
  assert.equal(await main.locator(".llatia-settings-panel .ant-alert-error").count(), 0, "Saving a backend setting must not report a false error");
  assert.equal(await main.evaluate(async () => (await window.llatia.invoke("config.section", { sectionId: "advanced" })).fields.find(field => field.key === "skills.creation_nudge_interval").value), 0);
  await main.screenshot({ path: path.join(data, "backend-setting-saved.png"), fullPage: true });
  await main.evaluate(async port => {
    const endpoint = await window.llatia.invoke("endpoints.save", { id: "desktop-fixture", name: "Desktop fixture", baseUrl: `http://127.0.0.1:${port}/v1`, model: "desktop-fixture", apiKey: "fixture-only", makeDefault: true, discoverModels: false, secretAction: "replace" });
    await window.llatia.invoke("endpoints.activate", { id: endpoint.id });
    await window.llatia.useAsDefault();
  }, model.address().port);
  await main.getByRole("button", { name: "返回工作区", exact: true }).click();
  await main.getByText("Chat", { exact: true }).first().click();
  await main.getByRole("button", { name: /新建任务|新建对话/ }).first().click();
  const input = main.locator("textarea:visible").first();
  await input.fill("Verify the native desktop Agent connection.");
  await input.press("Enter");
  await main.getByText("Native desktop connected.", { exact: true }).first().waitFor({ timeout: 45000 });
  await main.getByText(/云端 AI|本地 AI|LATIA Agent · 本地 \/ 云端/).first().waitFor({ timeout: 15000 });
  await main.getByRole("button", { name: "TIALLA 账号菜单", exact: true }).waitFor();
  await main.getByText("登录 TIALLA", { exact: true }).waitFor();
  await main.evaluate(() => { window.llatia.onAccountChanged(state => { window.__accountSmokeState = state; }); });
  const mainWindow = await application.browserWindow(main);
  await mainWindow.evaluate(window => {
    window.webContents.send("tialla:account-changed", { status: "signedIn", message: "Fixture account", profile: { uuid: "fixture", userid: "latia-fixture", username: "TIALLA Test Account", email: "fixture@example.invalid", isEmailVerified: true } });
  });
  await main.waitForFunction(() => window.__accountSmokeState?.profile?.username === "TIALLA Test Account");
  await main.getByText("TIALLA Test Account", { exact: true }).waitFor();
  await main.getByRole("button", { name: "TIALLA 账号菜单", exact: true }).click();
  await main.getByRole("menuitem", { name: "管理 TIALLA 账号", exact: true }).waitFor();
  await main.keyboard.press("Escape");
  const pet = application.windows().find(page => page.url().endsWith("/renderer/index.html"));
  assert.ok(pet, "Desktop pet window must exist");
  await pet.waitForFunction(() => document.body.dataset.petState === "ready", undefined, { timeout: 15000 });
  const petDiagnostics = await pet.evaluate(() => window.__latiaPet.getDiagnostics());
  assert.equal(petDiagnostics.frames, 8);
  assert.ok(petDiagnostics.drawCount > 0);
  await pet.screenshot({ path: path.join(data, "desktop-pet.png"), omitBackground: true });
  await main.screenshot({ path: path.join(data, "conversation.png"), fullPage: true });
  assert.deepEqual(errors, [], "Renderer must not crash");
  const petSwitch = main.getByRole('switch', { name: '显示桌面伙伴', exact: true });
  assert.equal(await petSwitch.isChecked(), true);
  await petSwitch.click();
  await main.waitForFunction(async () => (await window.settings.getGeneral()).petVisible === false);
  const petWindow = await application.browserWindow(pet);
  assert.equal(await petWindow.evaluate(window => window.isVisible()), false, 'Switch must hide the companion');
  await application.close();
  application = await electron.launch({ executablePath: packagedExecutable, args, cwd: root, env: environment, timeout: 45000 });
  main = undefined;
  for (let n=0;n<160;n++) {
    main=application.windows().find(window => window.url().includes('/renderer/react/index.html'));
    if(main) break;
    await new Promise(resolve => setTimeout(resolve,250));
  }
  assert.ok(main, 'Workspace must reopen');
  await main.waitForFunction(() => Boolean(window.settings));
  const restartedSwitch = main.getByRole('switch', { name: '显示桌面伙伴', exact: true });
  await restartedSwitch.waitFor();
  assert.equal(await restartedSwitch.isChecked(), false, 'Companion must stay disabled after restart');
  assert.equal(await main.evaluate(async () => (await window.settings.getGeneral()).petVisible), false);
  await restartedSwitch.click();
  await main.waitForFunction(async () => (await window.settings.getGeneral()).petVisible === true);
  let restartedPet;
  for (let n=0;n<120;n++) {
    restartedPet=application.windows().find(page => page.url().endsWith('/renderer/index.html'));
    if(restartedPet) break;
    await new Promise(resolve => setTimeout(resolve,250));
  }
  assert.ok(restartedPet);
  await restartedPet.waitForFunction(() => document.body.dataset.petState === 'ready');
  assert.equal(await (await application.browserWindow(restartedPet)).evaluate(window => window.isVisible()), true, 'Switch must restore the companion');
  console.log('PASS companion switch: hide, persist across restart, and show again.');
  console.log(`PASS native desktop settings and layout: ${data}`);
} catch (error) {
  if (main && !main.isClosed()) { await writeFile(path.join(data, "failure.txt"), await main.locator("body").innerText()); await main.screenshot({ path: path.join(data, "failure.png"), fullPage: true }); }
  throw error;
} finally {
  await writeFile(path.join(data, "page-errors.json"), JSON.stringify(errors, null, 2));
  await application.close();
  model.closeAllConnections();
  await new Promise(resolve => model.close(resolve));
}
