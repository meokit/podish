import {resetDataVolume} from './podish-data-volume.mjs';

self.onmessage = async ({data}) => {
    try {
        await resetDataVolume(data);
        self.postMessage({ok: true});
    } catch (error) {
        self.postMessage({ok: false, error: String(error.message || error)});
    }
};
