import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import { App } from "./app/App";
import "./styles/main.scss";

// Bootstrap only: mount the app. Feature logic lives in src/features, wiring in src/app.
const rootEl = document.getElementById("root");
if (!rootEl) throw new Error("Missing #root element");
createRoot(rootEl).render(
  <StrictMode>
    <App />
  </StrictMode>,
);
