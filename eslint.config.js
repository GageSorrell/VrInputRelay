/**
 * Monorepo-wide ESLint configuration.
 *
 * @file      eslint.config.js
 * @author    Gage Sorrell <gage@sorrell.sh>
 * @copyright (c) 2026 Gage Sorrell
 * @license   MIT
 */

import PackageConfig from "./Package/eslint.config.js";
import { defineConfig, globalIgnores } from "eslint/config";

export default defineConfig(
    globalIgnores([ "**/Distribution/", "**/Intermediate/", "**/bin/", "**/obj/" ]),
    PackageConfig
);
