# Podish CLI

Use global options before the command and command options before the image or
container name. The examples use `podish` for the CLI executable. From a source
checkout, use `dotnet run --project Podish.Cli --` in its place.

## Storage

Podish selects its storage directory in this order.

1. The global `--root DIRECTORY` option, also spelled `--prefix DIRECTORY`.
2. The `PODISH_PREFIX` environment variable.
3. `$HOME/.podish` or the platform's home directory when `HOME` is unset.

Relative overrides are resolved from the working directory when you invoke
Podish. The selected directory contains `oci/images` for runnable images,
`images` for explicitly unpacked images, `containers` for container metadata,
writable layers and container logs, `logs` for automatically generated debug
and trace logs, and `events.jsonl` for runtime events. Explicit output files,
bind mounts, local root filesystems, and Android data volumes use the paths
you supply.

To keep using an existing project store, point Podish at the old directory
itself. Repeat the option or set `PODISH_PREFIX` for the session.

```sh
podish --root /path/to/project/.fiberpod ps -a
export PODISH_PREFIX=/path/to/project/.fiberpod
podish images
```

## Commands

| Shortcut | Grouped spelling | Behavior |
| --- | --- | --- |
| `run [OPTIONS] IMAGE [COMMAND [ARG...]]` | `container run` | Run an image in a new foreground container. Pull it into the local store if missing. |
| `start [OPTIONS] CONTAINER` | `container start` | Start an existing container in the foreground. A trailing command and args can override the stored command for this launch. |
| `ps [-a] [--format table\|json]` | `container ls`, `container list`, `container ps` | List running containers, or all containers with `-a`. |
| `rename CONTAINER NAME` | `container rename` | Rename a container. |
| `rm CONTAINER...` | `container rm` | Remove container state. The existing `--force` option removes state even for a container marked running. |
| `logs [-t] CONTAINER` | `container logs` | Read saved container logs, with optional timestamps. |
| `export [-o FILE] CONTAINER` | `container export` | Export an image-backed container filesystem as tar. The default output is stdout. |
| `pull [--platform PLATFORM] IMAGE` | `image pull` | Pull into the runnable OCI store. Use `--extract` to unpack into `images` instead. |
| `images` | `image ls`, `image list` | List locally stored OCI images. |
| `rmi IMAGE...` | `image rm` | Remove local images. |
| `import ROOTFS_TAR [REFERENCE]` | `image import` | Import a root filesystem tar as an image. |
| `save [-o FILE] IMAGE...` | `image save` | Save an OCI archive. The default output is stdout. |
| `load [-i FILE]` | `image load` | Load an OCI archive. The default input is stdin. |
| `events [--format default\|json]` | | Read recorded runtime events. |
| `android-run` | `android run --config FILE --image IMAGE` | Launch a device profile with a prepared Android ARM64 OCI image. Use `--dry-run` to see the generated guest launch arguments. |
| `data-export` | `volume export -o FILE DIRECTORY` | Export a stopped native SilkFS data volume. |

The previous `pull --store-oci` spelling still selects OCI storage.
Fully qualified registry references such as `docker.io/i386/alpine:latest`
can be used for registry pulls.

```sh
podish pull docker.io/i386/alpine:latest
podish run --rm -it docker.io/i386/alpine:latest /bin/sh
podish image save docker.io/i386/alpine:latest | podish --root ./backup image load
```

## Guest options

Use `run --rootfs [OPTIONS] DIRECTORY [COMMAND [ARG...]]` for a local root
filesystem. The existing `--rootfs DIRECTORY` option form also works.
For image runs, everything after the image is forwarded to the guest. For
root filesystem runs, guest arguments begin at the command. An optional
`--` before the guest command marks that boundary explicitly. Use `-h` for CLI
help and `--hostname` to set the guest hostname.

Container options include `-it` for a terminal, `-v HOST:GUEST[:ro]` for a bind
mount, `-e KEY=VALUE` for environment variables, `-u USER[:GROUP]`, `-m SIZE`,
`--init`, `--rm`, `--platform`, `--name`, and port publishing with
`--network private -p HOST_PORT:GUEST_PORT`. Use absolute host mount paths when
you intend to restart a container from another working directory.

Podish also exposes emulator controls. Use `--vcpus` for guest CPU count,
`--cpu-opt NAME=VALUE` for CPU engine options, `--strace` for syscall tracing,
and `--fs-backend` for the guest filesystem implementation. The legacy
`-XX:NAME=VALUE` CPU spelling remains accepted before the guest command. Run
`podish run --help` for the display, sound, Binder, and separate data volume
options.
