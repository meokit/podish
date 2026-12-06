// Emscripten imports for the worker-owned SQLite VFS.
mergeInto(LibraryManager.library, {
    podish_opfs_open__deps: ['$UTF8ToString'],
    podish_opfs_open: (path, create) => globalThis.podishSqliteIo.open(UTF8ToString(path), create),
    podish_opfs_close__deps: ['$UTF8ToString'],
    podish_opfs_close: path => globalThis.podishSqliteIo.close(UTF8ToString(path)),
    podish_opfs_read__deps: ['$UTF8ToString'],
    podish_opfs_read: (path, offset, buffer, length) =>
        globalThis.podishSqliteIo.read(UTF8ToString(path), offset, HEAPU8.subarray(buffer >>> 0, (buffer >>> 0) + length)),
    podish_opfs_write__deps: ['$UTF8ToString'],
    podish_opfs_write: (path, offset, buffer, length) =>
        globalThis.podishSqliteIo.write(UTF8ToString(path), offset, HEAPU8.subarray(buffer >>> 0, (buffer >>> 0) + length)),
    podish_opfs_truncate__deps: ['$UTF8ToString'],
    podish_opfs_truncate: (path, size) => globalThis.podishSqliteIo.truncate(UTF8ToString(path), size),
    podish_opfs_flush__deps: ['$UTF8ToString'],
    podish_opfs_flush: path => globalThis.podishSqliteIo.flush(UTF8ToString(path)),
    podish_opfs_size__deps: ['$UTF8ToString'],
    podish_opfs_size: path => globalThis.podishSqliteIo.size(UTF8ToString(path)),
    podish_opfs_exists__deps: ['$UTF8ToString'],
    podish_opfs_exists: path => globalThis.podishSqliteIo.exists(UTF8ToString(path)),
    podish_opfs_delete__deps: ['$UTF8ToString'],
    podish_opfs_delete: path => globalThis.podishSqliteIo.delete(UTF8ToString(path)),
});
