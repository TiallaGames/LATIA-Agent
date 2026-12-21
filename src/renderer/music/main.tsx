import React from "react";
import { createRoot } from "react-dom/client";
import "../ui/theme";
import "./player.css";
import { App } from "./App";
import { initUiLocale } from "../react/i18n";

const container = document.getElementById("latia-music-root");
if (!container) {
  throw new Error("Root element #latia-music-root not found");
}

const root = createRoot(container);
void initUiLocale().finally(() => {
  root.render(
    <React.StrictMode>
      <App />
    </React.StrictMode>,
  );
});
