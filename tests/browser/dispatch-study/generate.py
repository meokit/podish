#!/usr/bin/env python3
"""Emit a finite 16B-slot threaded-interpreter benchmark with identical retirement and checksum semantics."""
import argparse, json, os, shutil, subprocess
from pathlib import Path

OUT = Path(__file__).resolve().parent
VARIANTS = ("indirect-grow", "indirect-fixed", "typed-null", "typed-nonnull", "ref-null", "ref-nonnull", "direct-tail", "loop", "fused4", "cross")
SLOTS, BASE, STRIDE = 4096, 4096, 16
MASK = SLOTS * STRIDE - 1
ABI = '(param $state i32) (param $current i32) (param $budget i64) (param $flags i32) (result i64)'
ARGS = '(local.get $state) (local.get $current) (local.get $budget) (local.get $flags)'
NEXT = f'(local.set $current (i32.add (i32.const {BASE}) (i32.and (i32.add (i32.sub (local.get $current) (i32.const {BASE})) (i32.const {STRIDE})) (i32.const {MASK}))))'
RETIRE = '(local.set $budget (i64.sub (local.get $budget) (i64.const 1)))\n(if (i64.eqz (local.get $budget)) (then (return (local.get $budget))))'

def step(value):
    return f'(i64.store (local.get $state) (i64.add (i64.load (local.get $state)) {value}))\n{RETIRE}\n{NEXT}'

def indirect():
    return f'(return_call_indirect $t (type $h) {ARGS} (i32.load (local.get $current)))'

def table_type(v):
    return "(ref null $h)" if v in ("typed-null","ref-null") else "(ref $h)" if v in ("typed-nonnull","ref-nonnull") else "funcref"

def table(v,k,other=False):
    t=table_type(v)
    if other:
        return f'(import "env" "table" (table $t {k} funcref))'
    limits=str(k) if v in ("indirect-grow","cross") else f'{k} {k}'
    init=' (ref.func $h0)' if t=='(ref $h)' else ''
    return f'(table $t {limits} {t}{init})\n(export "table" (table $t))'

def elements(v,k,other=False):
    t=table_type(v)
    if other:
        return '\n'.join(f'(elem (i32.const {j}) func $h{j})' for j in range(k) if j%2==1 or k==1)
    if t=="funcref":return f'(elem (i32.const 0) func {" ".join("$h"+str(j) for j in range(k))})'
    return f'(elem (i32.const 0) {t} {" ".join("(ref.func $h"+str(j)+")" for j in range(k))})'

def handler(v,k,j):
    body=step(f'(i64.const {j+1})')
    if v=='direct-tail': tail=f'(return_call $h{(j+1)%k} {ARGS})'
    elif v in ('ref-null','ref-nonnull'):tail=f'(return_call_ref $h {ARGS} (table.get $t (i32.load (local.get $current))))'
    else:tail=indirect()
    if v=='fused4':
        # Execute 4 virtual ops with an identical per-op retirement check and
        # writeback; the latter 3 use the ID as an immediate. This is an
        # optimistic fusion model, not a pure dispatch-only comparison.
        body+='\n'+('\n'.join(step('(i64.extend_i32_u (i32.add (i32.load (local.get $current)) (i32.const 1)))') for _ in range(3)))
    return f'(func $h{j} (type $h) {ABI}\n{body}\n{tail}\n)'

def loop(k):
    select=f'(br_table {" ".join("$c"+str(j) for j in range(k))} $bad (i32.load (local.get $current)))'
    body=select
    for j in range(k):
        body=f'(block $c{j}\n{body}\n)\n{step(f"(i64.const {j+1})")}\n(br $again)'
    return f'(func $dispatch (type $h) {ABI}\n(loop $again\n(block $bad\n{body}\n)\n(unreachable)\n)\n(unreachable))'

def run(v):
    call=f'(call $h0 (i32.const 256) (i32.const {BASE}) (local.get $n) (i32.const 0))' if v=='direct-tail' else (
        f'(call $dispatch (i32.const 256) (i32.const {BASE}) (local.get $n) (i32.const 0))' if v=='loop' else
        f'(call_indirect $t (type $h) (i32.const 256) (i32.const {BASE}) (local.get $n) (i32.const 0) (i32.load (i32.const {BASE})))')
    return f'''(func (export "run") (param $n i64) (result i64)
      (local $remaining i64)
      (i64.store (i32.const 256) (i64.const 0))
      (i64.store (i32.const 264) (i64.const 0))
      (if (i64.eqz (local.get $n)) (then (return (i64.const 0))))
      (local.set $remaining {call})
      (i64.store (i32.const 264) (i64.sub (local.get $n) (local.get $remaining)))
      (i64.load (i32.const 256))
    )'''

def emit(v,k,other=False,shared=True):
    shared_s=' shared' if shared else ''
    chunks=['(module','(type $h (func (param i32 i32 i64 i32) (result i64)))',
            f'(import "env" "memory" (memory $mem 2 2{shared_s}))']
    if v not in ('loop','direct-tail') or other:
        chunks += [table(v,k,other)]
    if v=='loop':chunks += [loop(k)]
    else:chunks += [handler(v,k,j) for j in range(k)]
    if v not in ('loop','direct-tail'):chunks += [elements(v,k,other)]
    if not other:chunks += [run(v)]
    chunks += [')']
    return '\n'.join(chunks)+'\n'

def main():
    p=argparse.ArgumentParser()
    p.add_argument('--handlers',default='1,4,16,64')
    p.add_argument('--variants',default=','.join(VARIANTS))
    p.add_argument('--wasm-as',default=os.environ.get('WASM_AS') or shutil.which('wasm-as'))
    p.add_argument('--unshared',action='store_true')
    args=p.parse_args()
    if not args.wasm_as: p.error('Binaryen wasm-as required: use --wasm-as or WASM_AS')
    output=OUT/('unshared' if args.unshared else 'shared')
    output.mkdir(exist_ok=True)
    manifest=[]
    for k in map(int,args.handlers.split(',')):
        if not 1 <= k <= SLOTS: raise ValueError('expected 1..4096 handlers')
        for v in args.variants.split(','):
            if v == 'direct-tail' and SLOTS % k:
                raise ValueError('direct-tail needs a full cycle at the trace boundary')
            if v not in VARIANTS: raise ValueError(v)
            stem=f'{v}-{k}'
            for other in ([False,True] if v=='cross' else [False]):
                name=stem+('-other' if other else '')
                wat=output/(name+'.wat')
                wasm=wat.with_suffix('.wasm')
                wat.write_text(emit(v,k,other,not args.unshared))
                subprocess.run([args.wasm_as,'--all-features','--debuginfo',str(wat),'-o',str(wasm)],check=True)
            manifest.append(dict(variant=v,handlers=k,name=stem,shared=not args.unshared,other=v=='cross'))
    (output/'manifest.json').write_text(json.dumps(manifest,indent=2)+'\n')
    print(f'generated {len(manifest)} cases in {output}')
if __name__=='__main__':main()
