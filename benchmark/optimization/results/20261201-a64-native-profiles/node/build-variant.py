#!/usr/bin/env python3
"""Relink an isolated native candidate with selected CMake/Ninja object changes."""

import argparse
import hashlib
import os
from pathlib import Path
import shlex
import shutil
import subprocess


HERE = Path(__file__).resolve().parent
SOURCE = Path('libfibercpu/src/aarch64_engine.cpp')
OBJECT = 'CMakeFiles/fibercpu_core.dir/src/aarch64_engine.cpp.o'
LIBRARY = 'libfibercpu.dylib'
GENERATOR = Path('scripts/gen_operand_specializations.py')
GENERATED = 'generated/aarch64_operands.cpp'


def ninja_command(build, target):
    commands = subprocess.check_output(['ninja', '-t', 'commands', target], cwd=build, text=True)
    return commands.splitlines()[-1]


def compile_unit(build, source, target, output):
    compile_args = shlex.split(ninja_command(build, target))
    compile_args[compile_args.index('-c') + 1] = str(source)
    compile_args[compile_args.index('-o') + 1] = str(output)
    compile_args[compile_args.index('-MF') + 1] = str(output.with_suffix('.d'))
    subprocess.run(compile_args, cwd=build, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path, help='existing pinned source directory')
    parser.add_argument('build', type=Path, help='existing dual-guest Release CMake/Ninja build')
    parser.add_argument('package', type=Path, help='existing managed CLI package to stage')
    parser.add_argument('output', type=Path)
    parser.add_argument('--resolver-patch', type=Path, help='apply an additional generated resolver patch')
    parser.add_argument('--reuse-engine', type=Path, help='reuse a previously compiled baked-region engine object')
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    source = output / 'source'
    staged = output / 'cli'
    shutil.copytree(args.package, staged)
    obj = args.reuse_engine.resolve() if args.reuse_engine else output / 'aarch64_engine.cpp.o'
    if not args.reuse_engine:
        edited = source / SOURCE
        edited.parent.mkdir(parents=True)
        shutil.copyfile(args.source / SOURCE, edited)
        subprocess.run(['git', 'apply', str(HERE / 'shared-baked-region.patch')], cwd=source, check=True)
        compile_unit(args.build, edited, OBJECT, obj)
    link = ninja_command(args.build, LIBRARY).removeprefix(': && ').partition(' && ')[0]
    link_args = shlex.split(link)
    link_args[link_args.index(OBJECT)] = str(obj)
    if args.resolver_patch:
        generator = source / GENERATOR
        generator.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(args.source / GENERATOR, generator)
        subprocess.run(['git', 'apply', str(args.resolver_patch.resolve())], cwd=source, check=True)
        generated = output / Path(GENERATED).name
        generation = shlex.split(ninja_command(args.build, GENERATED).partition(' && ')[2])
        generation[1] = str(generator)
        generation[generation.index('--output') + 1] = str(generated)
        subprocess.run(generation, cwd=args.build, check=True,
                       env=dict(os.environ, PYTHONPATH=str((args.source / 'scripts').resolve())))
        shards = sorted(output.glob(f'{generated.stem}_*.cpp'))
        for unit in [generated, *shards]:
            target = f'CMakeFiles/fibercpu_core.dir/generated/{unit.name}.o'
            generated_object = output / f'{unit.name}.o'
            compile_unit(args.build, unit, target, generated_object)
            link_args[link_args.index(target)] = str(generated_object)
    library = staged / LIBRARY
    next_library = library.with_suffix('.next.dylib')
    link_args[link_args.index('-o') + 1] = str(next_library)
    subprocess.run(link_args, cwd=args.build, check=True)
    os.replace(next_library, library)
    for binary in (args.build / LIBRARY, library):
        print(hashlib.sha256(binary.read_bytes()).hexdigest(), binary, flush=True)
    test_env = dict(os.environ, DYLD_LIBRARY_PATH=str(staged))
    subprocess.run(['ctest', '--test-dir', str(args.build), '--output-on-failure', '-R', 'aarch64'],
                   env=test_env, check=True)


if __name__ == '__main__':
    main()
