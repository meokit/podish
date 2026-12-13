import {createElement} from 'react'
import ReactDOM from 'react-dom/client'
import {policy as androidPolicy} from './android-device-config.js'
import {setDefaultVcpus} from './worker-client.js'
import {applyColorScheme} from './color-scheme'
import './index.css'
import './android-devices.css'

applyColorScheme()

const params = new URLSearchParams(globalThis.location.search)
// The Android-only Pages release injects a static product marker. The Linux
// deployment and local diagnostic query entrypoints keep their existing behaviour.
const dedicatedAndroid = document.querySelector('meta[name="podish-product"]')?.content === 'android'
const productMode = dedicatedAndroid || (params.get('devices') === 'android' && !params.has('android') && !params.has('import'))

if (productMode || (params.get('import') !== '1' && params.get('android')))
    setDefaultVcpus(androidPolicy.vcpus)

if (productMode) {
    document.title = dedicatedAndroid ? 'Andish — Android' : 'Podish — Android'
    document.querySelector('meta[name="description"]')?.setAttribute('content', 'Run Android 13 locally in your browser.')
} else {
    // Keep the Linux console's existing font styling. The Android device
    // welcome page uses system fonts and makes no third-party font requests.
    const fonts = document.createElement('link')
    fonts.rel = 'stylesheet'
    fonts.href = 'https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&family=JetBrains+Mono:wght@400;500&display=swap'
    document.head.appendChild(fonts)
}

const root = ReactDOM.createRoot(document.getElementById('root'))
root.render(<div role="status" className="p-6">Opening Podish…</div>)
const loadAndroid = () => import('./AndroidDevices')
const loadLinux = () => import('./App')
const entry = productMode ? loadAndroid() : loadLinux()
void entry.then(({default: App}) => root.render(createElement(App, {dedicatedAndroid})), error => {
    root.render(<div role="alert" className="p-6">Podish could not load: {String(error.message || error)}</div>)
})
