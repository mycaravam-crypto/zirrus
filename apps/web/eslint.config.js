import js from "@eslint/js";
import reactHooks from "eslint-plugin-react-hooks";
import globals from "globals";
import tseslint from "typescript-eslint";

export default tseslint.config(
  { ignores: ["dist"] },
  js.configs.recommended,
  ...tseslint.configs.strict,
  {
    files: ["**/*.{ts,tsx}"],
    languageOptions: { globals: globals.browser },
    plugins: { "react-hooks": reactHooks },
    rules: {
      ...reactHooks.configs.recommended.rules,
      // A shade-suffixed color ("red.9") turns Mantine's light Alert into a solid fill with unreadable
      // text; use the plain color ("red"), which keeps the light tint (WCAG AA in both color schemes).
      "no-restricted-syntax": [
        "error",
        {
          selector: "JSXOpeningElement[name.name='Alert'] > JSXAttribute[name.name='color'] > Literal[value=/\\./]",
          message: "Use a plain color on Alert (e.g. \"red\"), not a shade like \"red.9\".",
        },
      ],
    },
  },
);
