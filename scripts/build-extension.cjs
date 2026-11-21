const esbuild = require("esbuild");
const path = require("path");
const fs = require("fs");

const production = process.argv.includes("--production");
const watch = process.argv.includes("--watch");
const coverage = process.env.DEEPSEEK_AGENT_TEST_COVERAGE === "1";
const metafile = process.env.DEEPSEEK_AGENT_METAFILE === "1";

const projectRoot = path.resolve(__dirname, "..");

function resolveWithExtensions(basePath) {
  if (fs.existsSync(basePath) && fs.statSync(basePath).isFile()) {
    return basePath;
  }
  for (const ext of [".ts", ".tsx", ".js", ".jsx", "/index.ts", "/index.tsx", "/index.js"]) {
    const withExt = basePath + ext;
    if (fs.existsSync(withExt)) {
      return withExt;
    }
  }
  return basePath;
}

const aliasPlugin = {
  name: "alias",
  setup(build) {
    build.onResolve({ filter: /^@\// }, (args) => {
      return {
        path: resolveWithExtensions(
          path.resolve(projectRoot, "apps/vscode/src", args.path.slice(2)),
        ),
      };
    });
    build.onResolve({ filter: /^pac-proxy-agent$/ }, () => {
      return {
        path: path.resolve(
          projectRoot,
          "apps/vscode/src",
          "infrastructure",
          "browser",
          "PacProxyAgentStub.ts",
        ),
      };
    });
    build.onResolve({ filter: /^@webview\// }, (args) => {
      return {
        path: resolveWithExtensions(path.resolve(projectRoot, "apps/webview", args.path.slice(9))),
      };
    });
  },
};

const esbuildProblemMatcherPlugin = {
  name: "esbuild-problem-matcher",

  setup(build) {
    build.onStart(() => {
      console.log("[watch] build started");
    });
    build.onEnd((result) => {
      result.errors.forEach(({ text, location }) => {
        console.error(`✘ [ERROR] ${text}`);
        console.error(`    ${location.file}:${location.line}:${location.column}:`);
      });
      console.log("[watch] build finished");
    });
  },
};

async function main() {
  const ctx = await esbuild.context({
    entryPoints: ["apps/vscode/src/Extension.ts"],
    bundle: true,
    format: "cjs",
    // v8-to-istanbul misattributes ranges when different sources share a minified line.
    minify: production && !coverage,
    sourcemap: !production || coverage,
    sourcesContent: false,
    platform: "node",
    outfile: "dist/extension.js",
    external: ["vscode"],
    metafile,
    logLevel: "silent",
    plugins: [aliasPlugin, esbuildProblemMatcherPlugin],
  });
  if (watch) {
    await ctx.watch();
  } else {
    const result = await ctx.rebuild();
    if (metafile && result.metafile) {
      fs.writeFileSync(
        path.join(projectRoot, "dist", "extension.meta.json"),
        JSON.stringify(result.metafile),
      );
    }
    await ctx.dispose();
  }
}

main().catch((e) => {
  console.error(e);
  process.exit(1);
});
