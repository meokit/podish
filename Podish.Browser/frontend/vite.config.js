import {defineConfig} from 'vite'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'
import path from 'path'
import fs from 'fs'
import {fileURLToPath} from 'node:url'

const configDir = path.dirname(fileURLToPath(import.meta.url))
const repoRoot = path.resolve(configDir, '../..')

// Retire only assets recorded by the removed static experiment.
function cleanRetiredAngleAssets() {
    const marker = path.resolve(configDir, '.cache/static-angle-vite-assets.json')
    const out = path.resolve(configDir, '../wwwroot')
    if (fs.existsSync(marker)) {
        const names = JSON.parse(fs.readFileSync(marker, 'utf8'))
        if (!Array.isArray(names) || !names.every(name => typeof name === 'string' &&
            /^assets\/[A-Za-z0-9_.-]+$/.test(name) && name !== 'assets/.' && name !== 'assets/..'))
            throw new Error('Invalid retired ANGLE asset ledger')
        for (const name of names) fs.rmSync(path.join(out, name), {force: true})
        fs.unlinkSync(marker)
    }
    // Vite's assets directory contains generated hashed JS/CSS chunks.
    // The output root itself also holds rootfs files and must not be emptied.
    const assets = path.join(out, 'assets')
    if (fs.existsSync(assets))
        for (const name of fs.readdirSync(assets))
            if (/^(?:App|AndroidDevices|index|worker-client)-[A-Za-z0-9_-]{8}\.(?:js|css)(?:\.(?:br|gz))?$/.test(name))
                fs.rmSync(path.join(assets, name), {force: true})
    for (const suffix of ['', '.br', '.gz'])
        fs.rmSync(path.join(out, 'static-angle-dispatch.mjs' + suffix), {force: true})
}

export default defineConfig(({command}) => {
    if (command === 'build') cleanRetiredAngleAssets()
    return {
        plugins: [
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
