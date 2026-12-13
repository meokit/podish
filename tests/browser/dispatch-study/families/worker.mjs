import {sweep} from "./sweep.mjs";

self.onmessage = async ({data: options}) => {
  try {
    const root = new URL("../" + options.dir + "/", import.meta.url);
    const result = await sweep(async name => {
      const res = await fetch(new URL(name, root));
      if (!res.ok) throw Error(name + ": " + res.status);
      return res.arrayBuffer();
    }, options);
    self.postMessage({...result, crossOriginIsolated: self.crossOriginIsolated});
  } catch (e) {
    self.postMessage({error: String(e)});
  }
};
