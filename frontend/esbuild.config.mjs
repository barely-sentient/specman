// esbuild build (no Vite): bundles React+TS, compiles Sass via esbuild-sass-plugin,
// emits content-hashed assets and a generated index.html into the .NET wwwroot.
import * as esbuild from "esbuild";
import { sassPlugin } from "esbuild-sass-plugin";
import { rmSync, readFileSync, writeFileSync, mkdirSync, readdirSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const outdir = join(here, "..", "src", "Specman.Cli", "wwwroot");
const assetsDir = join(outdir, "assets");

rmSync(assetsDir, { recursive: true, force: true });
mkdirSync(assetsDir, { recursive: true });

const result = await esbuild.build({
  entryPoints: [join(here, "src", "main.tsx")],
  bundle: true,
  outdir,
  entryNames: "assets/app-[hash]",
  chunkNames: "assets/chunk-[hash]",
  assetNames: "assets/asset-[hash]",
  metafile: true,
  minify: true,
  sourcemap: false,
  target: "es2022",
  jsx: "automatic",
  define: { "process.env.NODE_ENV": "\"production\"" },
  plugins: [sassPlugin()],
  logLevel: "info",
});

const outputs = Object.keys(result.metafile.outputs);
const js = outputs.find((f) => f.endsWith(".js") && f.includes("app-") && !f.includes("chunk-"));
const css = outputs.find((f) => f.endsWith(".css"));
if (!js) throw new Error("esbuild produced no JS entry: " + outputs.join(", "));

const base = (p) => p.split(/[\\/]/).pop();
let html = readFileSync(join(here, "index.html"), "utf8");
html = html.replace("__SCRIPT__", `/assets/${base(js)}`);
html = html.replace("__STYLE__", css ? `/assets/${base(css)}` : "");
if (!css) html = html.replace(/<link[^>]*__STYLE__[^>]*>\s*/g, "");
writeFileSync(join(outdir, "index.html"), html);
console.log("Built editor:", readdirSync(assetsDir).join(", "));
