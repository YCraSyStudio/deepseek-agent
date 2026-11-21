import typescriptEslint from "typescript-eslint";

export default [
  {
    plugins: {
      "@typescript-eslint": typescriptEslint.plugin,
    },

    languageOptions: {
      parser: typescriptEslint.parser,
      ecmaVersion: 2022,
      sourceType: "module",
    },

    rules: {
      complexity: ["error", 15],
      curly: "warn",
      eqeqeq: "warn",
      "no-throw-literal": "warn",
    },
  },
  {
    files: ["apps/vscode/src/contracts/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: [
                "@/application/**",
                "@/domain/**",
                "@/extension/**",
                "@/infrastructure/**",
                "@/vscode/**",
                "@webview/**",
                "react",
                "react/**",
                "vscode",
                "node:*",
              ],
              message:
                "Contracts may depend only on other contracts and shared framework-free utilities.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["apps/vscode/src/domain/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: [
                "@/application/**",
                "@/contracts/**",
                "@/extension/**",
                "@/infrastructure/**",
                "@/vscode/**",
                "@webview/**",
                "react",
                "react/**",
                "vscode",
                "node:*",
              ],
              message:
                "Domain must remain independent from application, transports, providers, VS Code, Node, and React.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["apps/vscode/src/application/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: [
                "@/extension/**",
                "@/infrastructure/**",
                "@/vscode/**",
                "@webview/**",
                "react",
                "react/**",
                "vscode",
              ],
              message:
                "Application may depend only on domain, contracts, application modules, and shared utilities.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["apps/vscode/src/infrastructure/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: [
                "@/extension/**",
                "@/vscode/**",
                "@webview/**",
                "react",
                "react/**",
                "vscode",
              ],
              message:
                "Infrastructure implements application ports and must not depend on VS Code, the extension shell, or React.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["apps/vscode/src/vscode/**/*.{ts,tsx}"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: ["@/extension/**", "@webview/**", "react", "react/**"],
              message:
                "VS Code adapters must not depend on the composition root or the React webview.",
            },
          ],
        },
      ],
    },
  },
  {
    files: ["apps/webview/**/*.{ts,tsx}"],
    ignores: ["apps/webview/vite.config.mts"],
    rules: {
      "no-restricted-imports": [
        "error",
        {
          patterns: [
            {
              group: [
                "@/application/**",
                "@/domain/**",
                "@/extension/**",
                "@/infrastructure/**",
                "@/vscode/**",
                "vscode",
                "node:*",
              ],
              message:
                "The webview may depend only on contracts, shared browser-safe utilities, and UI modules.",
            },
          ],
        },
      ],
    },
  },
];
