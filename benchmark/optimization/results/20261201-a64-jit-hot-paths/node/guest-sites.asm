
/private/tmp/podish-arm64-native-gap.9qkwpxuT/panel-root/opt/bench/node:	file format elf64-littleaarch64

Disassembly of section .text:

0000000000fb21a8 <_ZN2v88internal7Scanner4NextEv>:
  fb2214: b0007d40     	adrp	x0, 0x1f5b000 <_ZZN2v88internal13ScannerStream10ForTestingEPKtmE30non_null_empty_uint16_t_string+0x218>
  fb2218: 910ec000     	add	x0, x0, #0x3b0
  fb221c: 3874c816     	ldrb	w22, [x0, w20, sxtw]
  fb2220: 7101cadf     	cmp	w22, #0x72
  fb2224: 540000a9     	b.ls	0xfb2238 <_ZN2v88internal7Scanner4NextEv+0x90>
  fb2228: 90007940     	adrp	x0, 0x1eda000 <_ZN2v812HeapProfiler16kUnknownObjectIdE+0x124>
  fb222c: 911ae000     	add	x0, x0, #0x6b8
  fb2230: a9046bf9     	stp	x25, x26, [sp, #0x40]
  fb2234: 942523b7     	bl	0x18fb110 <_Z8V8_FatalPKcz>
  fb2238: b0007d40     	adrp	x0, 0x1f5b000 <_ZZN2v88internal13ScannerStream10ForTestingEPKtmE30non_null_empty_uint16_t_string+0x218>
  fb223c: 91063000     	add	x0, x0, #0x18c
  fb2240: 78765800     	ldrh	w0, [x0, w22, uxtw #1]
  fb2244: 10000061     	adr	x1, 0xfb2250 <_ZN2v88internal7Scanner4NextEv+0xa8>
  fb2248: 8b20a820     	add	x0, x1, w0, sxth #2
  fb224c: d61f0000     	br	x0

/private/tmp/podish-arm64-native-gap.9qkwpxuT/panel-root/opt/bench/node:	file format elf64-littleaarch64

Disassembly of section .text:

0000000000fa6fb0 <_ZSt9__find_ifIPKtN9__gnu_cxx5__ops10_Iter_predIZN2v88internal20Utf16CharacterStream12AdvanceUntilIZNS6_7Scanner28ScanIdentifierOrKeywordInnerEvEUliE_EEiT_EUltE_EEESB_SB_SB_T0_St26random_access_iterator_tag.constprop.73>:
  fa70e4: f94002a0     	ldr	x0, [x21]
  fa70e8: 12001c36     	and	w22, w1, #0xff
  fa70ec: f9400c14     	ldr	x20, [x0, #0x18]
  fa70f0: 9100229b     	add	x27, x20, #0x8
  fa70f4: f9400a80     	ldr	x0, [x20, #0x10]
  fa70f8: b9401361     	ldr	w1, [x27, #0x10]
  fa70fc: 6b00003f     	cmp	w1, w0
  fa7100: 54000a8a     	b.ge	0xfa7250 <_ZSt9__find_ifIPKtN9__gnu_cxx5__ops10_Iter_predIZN2v88internal20Utf16CharacterStream12AdvanceUntilIZNS6_7Scanner28ScanIdentifierOrKeywordInnerEvEUliE_EEiT_EUltE_EEESB_SB_SB_T0_St26random_access_iterator_tag.constprop.73+0x2a0>
  fa7104: f9400680     	ldr	x0, [x20, #0x8]
  fa7108: 91001274     	add	x20, x19, #0x4
  fa710c: 3821c816     	strb	w22, [x0, w1, sxtw]
  fa7110: b9401360     	ldr	w0, [x27, #0x10]
  fa7114: 11000400     	add	w0, w0, #0x1
  fa7118: b9001360     	str	w0, [x27, #0x10]
  fa711c: 79400a61     	ldrh	w1, [x19, #0x4]
  fa7120: 7101fc3f     	cmp	w1, #0x7f
  fa7124: 540008a8     	b.hi	0xfa7238 <_ZSt9__find_ifIPKtN9__gnu_cxx5__ops10_Iter_predIZN2v88internal20Utf16CharacterStream12AdvanceUntilIZNS6_7Scanner28ScanIdentifierOrKeywordInnerEvEUliE_EEiT_EUltE_EEESB_SB_SB_T0_St26random_access_iterator_tag.constprop.73+0x288>
  fa7128: f94006a3     	ldr	x3, [x21, #0x8]
  fa712c: 3861cb00     	ldrb	w0, [x24, w1, sxtw]
  fa7130: 39400062     	ldrb	w2, [x3]
  fa7134: 2a020002     	orr	w2, w0, w2
  fa7138: 39000062     	strb	w2, [x3]
  fa713c: 3707fc40     	tbnz	w0, #0x0, 0xfa70c4 <_ZSt9__find_ifIPKtN9__gnu_cxx5__ops10_Iter_predIZN2v88internal20Utf16CharacterStream12AdvanceUntilIZNS6_7Scanner28ScanIdentifierOrKeywordInnerEvEUliE_EEiT_EUltE_EEESB_SB_SB_T0_St26random_access_iterator_tag.constprop.73+0x114>
  fa7140: f94002a0     	ldr	x0, [x21]
  fa7144: 12001c36     	and	w22, w1, #0xff
  fa7148: f9400c14     	ldr	x20, [x0, #0x18]
  fa714c: 9100229b     	add	x27, x20, #0x8
  fa7150: f9400a80     	ldr	x0, [x20, #0x10]
  fa7154: b9401361     	ldr	w1, [x27, #0x10]
  fa7158: 6b00003f     	cmp	w1, w0
  fa715c: 5400082a     	b.ge	0xfa7260 <_ZSt9__find_ifIPKtN9__gnu_cxx5__ops10_Iter_predIZN2v88internal20Utf16CharacterStream12AdvanceUntilIZNS6_7Scanner28ScanIdentifierOrKeywordInnerEvEUliE_EEiT_EUltE_EEESB_SB_SB_T0_St26random_access_iterator_tag.constprop.73+0x2b0>
  fa7160: f9400680     	ldr	x0, [x20, #0x8]
  fa7164: 91001a74     	add	x20, x19, #0x6
  fa7168: 3821c816     	strb	w22, [x0, w1, sxtw]
  fa716c: b9401360     	ldr	w0, [x27, #0x10]
  fa7170: 11000400     	add	w0, w0, #0x1
  fa7174: b9001360     	str	w0, [x27, #0x10]
  fa7178: 79400e61     	ldrh	w1, [x19, #0x6]
  fa717c: 7101fc3f     	cmp	w1, #0x7f
  fa7180: 540005c8     	b.hi	0xfa7238 <_ZSt9__find_ifIPKtN9__gnu_cxx5__ops10_Iter_predIZN2v88internal20Utf16CharacterStream12AdvanceUntilIZNS6_7Scanner28ScanIdentifierOrKeywordInnerEvEUliE_EEiT_EUltE_EEESB_SB_SB_T0_St26random_access_iterator_tag.constprop.73+0x288>

/private/tmp/podish-aarch64-smp.h3tBaM3i/store/.fiberpod/images/arm64@docker.io_library_node_16-bullseye-slim/usr/local/bin/node:	file format elf64-littleaarch64

Disassembly of section .text:

00000000014e2cb0 <longest_match>:
 14e2cb0: b940fc02     	ldr	w2, [x0, #0xfc]
 14e2cb4: d503233f     	paciasp
 14e2cb8: f9405808     	ldr	x8, [x0, #0xb0]
 14e2cbc: 11041849     	add	w9, w2, #0x106
 14e2cc0: b9410807     	ldr	w7, [x0, #0x108]
 14e2cc4: 2a0203ee     	mov	w14, w2
 14e2cc8: b940a003     	ldr	w3, [x0, #0xa0]
 14e2ccc: 8b0e010d     	add	x13, x8, x14
 14e2cd0: b9410c06     	ldr	w6, [x0, #0x10c]
 14e2cd4: 910409ce     	add	x14, x14, #0x102
 14e2cd8: 5104186a     	sub	w10, w3, #0x106
 14e2cdc: b9411c05     	ldr	w5, [x0, #0x11c]
 14e2ce0: 6b0a005f     	cmp	w2, w10
 14e2ce4: b9410410     	ldr	w16, [x0, #0x104]
 14e2ce8: b9412011     	ldr	w17, [x0, #0x120]
 14e2cec: 4b030129     	sub	w9, w9, w3
 14e2cf0: 8b27c1a4     	add	x4, x13, w7, sxtw
 14e2cf4: 1a9f8129     	csel	w9, w9, wzr, hi
 14e2cf8: 53027cc2     	lsr	w2, w6, #2
 14e2cfc: 6b0500ff     	cmp	w7, w5
 14e2d00: 1a862046     	csel	w6, w2, w6, hs
 14e2d04: 6b11021f     	cmp	w16, w17
 14e2d08: 52802052     	mov	w18, #0x102             // =258
 14e2d0c: b940a80c     	ldr	w12, [x0, #0xa8]
 14e2d10: 1a902231     	csel	w17, w17, w16, hs
 14e2d14: 385ff08f     	ldurb	w15, [x4, #-0x1]
 14e2d18: 3867c9aa     	ldrb	w10, [x13, w7, sxtw]
 14e2d1c: 8b0e010e     	add	x14, x8, x14
 14e2d20: f940600b     	ldr	x11, [x0, #0xc0]
 14e2d24: 14000007     	b	0x14e2d40 <longest_match+0x90>
 14e2d28: 0a0c0021     	and	w1, w1, w12
 14e2d2c: 78617961     	ldrh	w1, [x11, x1, lsl #1]
 14e2d30: 6b01013f     	cmp	w9, w1
 14e2d34: 54000942     	b.hs	0x14e2e5c <longest_match+0x1ac>
 14e2d38: 710004c6     	subs	w6, w6, #0x1
 14e2d3c: 54000900     	b.eq	0x14e2e5c <longest_match+0x1ac>
 14e2d40: 2a0103e4     	mov	w4, w1
 14e2d44: 93407ce3     	sxtw	x3, w7
 14e2d48: 8b040102     	add	x2, x8, x4
 14e2d4c: 3867c845     	ldrb	w5, [x2, w7, sxtw]
 14e2d50: 6b0a00bf     	cmp	w5, w10
 14e2d54: 54fffea1     	b.ne	0x14e2d28 <longest_match+0x78>
 14e2d58: 8b030043     	add	x3, x2, x3
 14e2d5c: 385ff063     	ldurb	w3, [x3, #-0x1]
 14e2d60: 6b0f007f     	cmp	w3, w15
 14e2d64: 54fffe21     	b.ne	0x14e2d28 <longest_match+0x78>
 14e2d68: 38646904     	ldrb	w4, [x8, x4]
 14e2d6c: 394001a3     	ldrb	w3, [x13]
 14e2d70: 6b03009f     	cmp	w4, w3
 14e2d74: 54fffda1     	b.ne	0x14e2d28 <longest_match+0x78>
 14e2d78: 39400444     	ldrb	w4, [x2, #0x1]
 14e2d7c: 394005a3     	ldrb	w3, [x13, #0x1]
 14e2d80: 6b03009f     	cmp	w4, w3
 14e2d84: 54fffd21     	b.ne	0x14e2d28 <longest_match+0x78>
 14e2d88: 91000842     	add	x2, x2, #0x2
 14e2d8c: 910009a3     	add	x3, x13, #0x2
 14e2d90: 39400465     	ldrb	w5, [x3, #0x1]
 14e2d94: 39400444     	ldrb	w4, [x2, #0x1]
 14e2d98: 6b0400bf     	cmp	w5, w4
 14e2d9c: 54000681     	b.ne	0x14e2e6c <longest_match+0x1bc>
 14e2da0: 39400865     	ldrb	w5, [x3, #0x2]
 14e2da4: 39400844     	ldrb	w4, [x2, #0x2]
 14e2da8: 6b0400bf     	cmp	w5, w4
 14e2dac: 54000641     	b.ne	0x14e2e74 <longest_match+0x1c4>
 14e2db0: 39400c65     	ldrb	w5, [x3, #0x3]
 14e2db4: 39400c44     	ldrb	w4, [x2, #0x3]
 14e2db8: 6b0400bf     	cmp	w5, w4
 14e2dbc: 54000601     	b.ne	0x14e2e7c <longest_match+0x1cc>
 14e2dc0: 39401065     	ldrb	w5, [x3, #0x4]
 14e2dc4: 39401044     	ldrb	w4, [x2, #0x4]
 14e2dc8: 6b0400bf     	cmp	w5, w4
 14e2dcc: 540005c1     	b.ne	0x14e2e84 <longest_match+0x1d4>
 14e2dd0: 39401465     	ldrb	w5, [x3, #0x5]
 14e2dd4: 39401444     	ldrb	w4, [x2, #0x5]
 14e2dd8: 6b0400bf     	cmp	w5, w4
 14e2ddc: 540005c1     	b.ne	0x14e2e94 <longest_match+0x1e4>
 14e2de0: 39401865     	ldrb	w5, [x3, #0x6]
 14e2de4: 39401844     	ldrb	w4, [x2, #0x6]
 14e2de8: 6b0400bf     	cmp	w5, w4
 14e2dec: 54000501     	b.ne	0x14e2e8c <longest_match+0x1dc>
 14e2df0: 39401c65     	ldrb	w5, [x3, #0x7]
 14e2df4: 39401c44     	ldrb	w4, [x2, #0x7]
 14e2df8: 6b0400bf     	cmp	w5, w4
 14e2dfc: 54000501     	b.ne	0x14e2e9c <longest_match+0x1ec>
 14e2e00: 38408c65     	ldrb	w5, [x3, #0x8]!
 14e2e04: 38408c44     	ldrb	w4, [x2, #0x8]!
 14e2e08: 6b0400bf     	cmp	w5, w4
 14e2e0c: 1a9f17e5     	cset	w5, eq
 14e2e10: eb0301df     	cmp	x14, x3
 14e2e14: 1a9f97e4     	cset	w4, hi
 14e2e18: 6a0400bf     	tst	w5, w4
 14e2e1c: 54fffba1     	b.ne	0x14e2d90 <longest_match+0xe0>
 14e2e20: cb0301c3     	sub	x3, x14, x3
 14e2e24: 4b030243     	sub	w3, w18, w3
 14e2e28: 6b0300ff     	cmp	w7, w3
 14e2e2c: 54fff7ea     	b.ge	0x14e2d28 <longest_match+0x78>
 14e2e30: b9010001     	str	w1, [x0, #0x100]
 14e2e34: 6b11007f     	cmp	w3, w17
 14e2e38: 5400036a     	b.ge	0x14e2ea4 <longest_match+0x1f4>
 14e2e3c: 0a0c0021     	and	w1, w1, w12
 14e2e40: 8b23c1a2     	add	x2, x13, w3, sxtw
 14e2e44: 3863c9aa     	ldrb	w10, [x13, w3, sxtw]
 14e2e48: 2a0303e7     	mov	w7, w3
 14e2e4c: 78617961     	ldrh	w1, [x11, x1, lsl #1]
 14e2e50: 385ff04f     	ldurb	w15, [x2, #-0x1]
 14e2e54: 6b01013f     	cmp	w9, w1
 14e2e58: 54fff703     	b.lo	0x14e2d38 <longest_match+0x88>
 14e2e5c: 6b1000ff     	cmp	w7, w16
 14e2e60: d50323bf     	autiasp
 14e2e64: 1a9090e0     	csel	w0, w7, w16, ls
 14e2e68: d65f03c0     	ret
 14e2e6c: 91000463     	add	x3, x3, #0x1
 14e2e70: 17ffffec     	b	0x14e2e20 <longest_match+0x170>
 14e2e74: 91000863     	add	x3, x3, #0x2
 14e2e78: 17ffffea     	b	0x14e2e20 <longest_match+0x170>
 14e2e7c: 91000c63     	add	x3, x3, #0x3
 14e2e80: 17ffffe8     	b	0x14e2e20 <longest_match+0x170>
 14e2e84: 91001063     	add	x3, x3, #0x4
 14e2e88: 17ffffe6     	b	0x14e2e20 <longest_match+0x170>
 14e2e8c: 91001863     	add	x3, x3, #0x6
 14e2e90: 17ffffe4     	b	0x14e2e20 <longest_match+0x170>
 14e2e94: 91001463     	add	x3, x3, #0x5
 14e2e98: 17ffffe2     	b	0x14e2e20 <longest_match+0x170>
 14e2e9c: 91001c63     	add	x3, x3, #0x7
 14e2ea0: 17ffffe0     	b	0x14e2e20 <longest_match+0x170>
 14e2ea4: 2a0303e7     	mov	w7, w3
 14e2ea8: 17ffffed     	b	0x14e2e5c <longest_match+0x1ac>
