import { useEffect, useState } from "react";
import type { TiallaAccountState } from "../../../shared/llatia";

export function useTiallaAccount() {
  const [account, setAccount] = useState<TiallaAccountState>({ status: "checking", message: "正在连接 TIALLA 账号服务" });
  useEffect(() => {
    let active = true;
    const api = window.llatia;
    if (!api) { setAccount({ status: "offline", message: "账号服务未连接" }); return; }
    let revision = 0;
    const update = (state: TiallaAccountState) => { if (active) setAccount(state); };
    const off = api.onAccountChanged(state => { revision++; update(state); });
    void api.invoke<TiallaAccountState>("account.state").then(state => { if (revision === 0) update(state); }).catch(() => { if (revision === 0) update({ status: "offline", message: "账号服务暂时无法连接，请点击重试" }); });
    return () => { active = false; off(); };
  }, []);
  return account;
}
