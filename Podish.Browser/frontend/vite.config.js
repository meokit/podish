import {defineConfig} from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import path from 'path'
import fs from 'fs'
import {fileURLToPath} from 'node:url'
import {cleanPreviousStaticAngleAssets, staticAngleOverlayPlugin} from './static-angle/overlay.mjs'

const configDir = path.dirname(fileURLToPath(import.meta.url))
const repoRoot = path.resolve(configDir, '../..')

export default defineConfig(({command, mode}) => {
    if (command === 'build') cleanPreviousStaticAngleAssets(configDir)
    return {
        plugins: [
            ...(mode === 'podish-static-angle' ? [staticAngleOverlayPlugin(configDir)] : []),
            react(),
            tailwindcss(),
            {
                name: 'copy-third-party-notices',
                closeBundle() {
                    const src = path.join(repoRoot, 'THIRD_PARTY_NOTICES.md')
                    const dest = path.join(configDir, 'dist', 'THIRD_PARTY_NOTICES.md')
                    if (fs.existsSync(src)) {
                        fs.mkdirSync(path.dirname(dest), { recursive: true })
                        fs.copyFileSync(src, dest)
                    }
                },
            },
        ],
        build: {
            outDir: '../wwwroot',
            emptyOutDir: false,
        },
        server: {
            headers: {
                'Cross-Origin-Embedder-Policy': 'require-corp',
                'Cross-Origin-Opener-Policy': 'same-origin',
            },
            proxy: {
                '/_framework': {
                    target: 'http://localhost:5000',
                    changeOrigin: true,
                },
            },
        },
    }
})
