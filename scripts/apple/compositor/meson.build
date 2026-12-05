project('podish-compositor', 'cpp', 'objcpp',
  default_options: ['buildtype=release', 'default_library=static', 'b_ndebug=true'])

vulkan_inc = include_directories(get_option('vulkan_headers'))
kosmickrisp_library = get_option('kosmickrisp_library')
diligent_source = get_option('diligent_source')
diligent_archive = get_option('diligent_archive')

framework_names = ['CoreFoundation', 'CoreGraphics', 'Foundation', 'IOSurface', 'Metal', 'QuartzCore']
compositor_args = [
  '-std=c++17',
  '-DPLATFORM_APPLE=1',
  '-I' + diligent_source,
  '-I' + diligent_source / 'ThirdParty' / 'volk',
]
if get_option('apple_platform') == 'macosx'
  framework_names += ['AppKit', 'IOKit']
  compositor_args += ['-DPLATFORM_MACOS=1']
  driver_rpath = '@loader_path/../../..'
else
  framework_names += ['UIKit']
  compositor_args += ['-DPLATFORM_IOS=1']
  driver_rpath = '@loader_path/..'
endif

shared_library('PodishCompositor',
  ['compositor.mm'],
  objcpp_args: compositor_args,
  name_prefix: '',
  include_directories: vulkan_inc,
  dependencies: dependency('appleframeworks', modules: framework_names),
  link_args: [
    '-ObjC',
    '-Wl,-dead_strip',
    '-Wl,-headerpad_max_install_names',
    '-Wl,-rpath,' + driver_rpath,
    kosmickrisp_library,
    '-Wl,-exported_symbols_list,' + meson.current_source_dir() / 'exports.txt',
    diligent_archive,
  ],
  link_depends: ['exports.txt', kosmickrisp_library, diligent_archive],
)
