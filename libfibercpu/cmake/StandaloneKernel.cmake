# Rust Fiberish.Netstack linkage for standalone engine executables.
# libfibercpu itself never links Rust; library-only, decode-only, and
# non-engine targets stay independent of Cargo and the Rust toolchain.

if(NOT DEFINED FIBERCPU_NETSTACK_LIBRARY)
    set(FIBERCPU_NETSTACK_LIBRARY "" CACHE FILEPATH
        "Prebuilt Fiberish.Netstack host library or Emscripten static archive for standalone engine executables")
endif()

function(fibercpu_link_standalone_kernel target)
    if(NOT TARGET "${target}")
        return()
    endif()
    get_target_property(_target_type "${target}" TYPE)
    if(NOT _target_type STREQUAL "EXECUTABLE")
        return()
    endif()

    set(_link_items)
    set(_rpath "")
    set(_runtime_dll "")
    set(_static_link FALSE)
    set(_cargo_byproducts)

    if(FIBERCPU_NETSTACK_LIBRARY)
        get_filename_component(_netstack "${FIBERCPU_NETSTACK_LIBRARY}" ABSOLUTE)
        if(NOT EXISTS "${_netstack}" OR IS_DIRECTORY "${_netstack}")
            message(FATAL_ERROR
                "FIBERCPU_NETSTACK_LIBRARY='${_netstack}' is not a Fiberish.Netstack library or archive "
                "required by standalone target '${target}'. Pass a prebuilt host library or Emscripten archive.")
        endif()
        string(TOLOWER "${_netstack}" _netstack_lower)
        get_filename_component(_netstack_dir "${_netstack}" DIRECTORY)
        get_filename_component(_netstack_name "${_netstack}" NAME)
        if(EMSCRIPTEN)
            if(NOT _netstack_lower MATCHES "\\.a$")
                message(FATAL_ERROR
                    "Standalone Emscripten target '${target}' requires a static archive in "
                    "FIBERCPU_NETSTACK_LIBRARY, got '${_netstack}'. Build Fiberish.Netstack for "
                    "wasm32-unknown-emscripten with shared memory (-pthread) and pass libfiberish_netstack.a.")
            endif()
            file(READ "${_netstack}" _netstack_magic LIMIT 8 HEX)
            if(NOT _netstack_magic STREQUAL "213c617263683e0a")
                message(FATAL_ERROR
                    "FIBERCPU_NETSTACK_LIBRARY='${_netstack}' is not a static archive (missing ar magic) "
                    "required by standalone target '${target}'.")
            endif()
            list(APPEND _link_items "${_netstack}")
        elseif(WIN32)
            if(_netstack_lower MATCHES "\\.dll$")
                set(_runtime_dll "${_netstack}")
                set(_import_library "")
                foreach(_candidate
                        "${_netstack}.lib"
                        "${_netstack_dir}/lib${_netstack_name}.a")
                    if(NOT _import_library AND EXISTS "${_candidate}")
                        set(_import_library "${_candidate}")
                    endif()
                endforeach()
                if(NOT _import_library)
                    message(FATAL_ERROR
                        "FIBERCPU_NETSTACK_LIBRARY='${_netstack}' has no matching import library for "
                        "standalone target '${target}'. Expected '${_netstack}.lib' or a matching MinGW "
                        "import archive alongside the DLL.")
                endif()
                list(APPEND _link_items "${_import_library}")
            elseif(_netstack_lower MATCHES "\\.dll\\.lib$")
                string(REGEX REPLACE "\\.lib$" "" _dll_name "${_netstack_name}")
                set(_runtime_dll "${_netstack_dir}/${_dll_name}")
                if(NOT EXISTS "${_runtime_dll}")
                    message(FATAL_ERROR
                        "FIBERCPU_NETSTACK_LIBRARY='${_netstack}' has no matching runtime DLL "
                        "'${_runtime_dll}' for standalone target '${target}'.")
                endif()
                list(APPEND _link_items "${_netstack}")
            elseif(_netstack_lower MATCHES "\\.dll\\.a$")
                string(REGEX REPLACE "\\.dll\\.a$" "" _dll_stem "${_netstack_name}")
                string(REGEX REPLACE "^lib" "" _dll_stem "${_dll_stem}")
                set(_runtime_dll "${_netstack_dir}/${_dll_stem}.dll")
                if(NOT EXISTS "${_runtime_dll}")
                    message(FATAL_ERROR
                        "FIBERCPU_NETSTACK_LIBRARY='${_netstack}' has no matching runtime DLL "
                        "'${_runtime_dll}' for standalone target '${target}'.")
                endif()
                list(APPEND _link_items "${_netstack}")
            else()
                list(APPEND _link_items "${_netstack}")
                if(_netstack_lower MATCHES "\\.(a|lib)$")
                    set(_static_link TRUE)
                endif()
            endif()
        else()
            list(APPEND _link_items "${_netstack}")
            if(_netstack_lower MATCHES "\\.a$")
                set(_static_link TRUE)
            else()
                set(_rpath "${_netstack_dir}")
            endif()
        endif()
    else()
        if(EMSCRIPTEN)
            message(FATAL_ERROR
                "Standalone Emscripten target '${target}' requires a compatible Rust archive. Configure with "
                "-DFIBERCPU_NETSTACK_LIBRARY=/absolute/path/to/libfiberish_netstack.a built for "
                "wasm32-unknown-emscripten with shared memory (-pthread).")
        elseif(CMAKE_CROSSCOMPILING)
            message(FATAL_ERROR
                "Cross-compiled standalone target '${target}' requires a compatible Rust library. Configure with "
                "-DFIBERCPU_NETSTACK_LIBRARY=/absolute/path/to/libfiberish_netstack built for "
                "${CMAKE_SYSTEM_NAME}/${CMAKE_SYSTEM_PROCESSOR}.")
        endif()
        find_program(FIBERCPU_NETSTACK_CARGO_EXECUTABLE NAMES cargo)
        if(NOT FIBERCPU_NETSTACK_CARGO_EXECUTABLE)
            message(FATAL_ERROR
                "Standalone target '${target}' needs the Rust Fiberish.Netstack library, but cargo was not found. "
                "Add cargo to PATH or configure with -DFIBERCPU_NETSTACK_LIBRARY=/path/to/prebuilt/library.")
        endif()
        get_filename_component(_repo_root "${CMAKE_CURRENT_FUNCTION_LIST_DIR}/../.." ABSOLUTE)
        set(_manifest "${_repo_root}/Fiberish.Netstack/Cargo.toml")
        if(NOT EXISTS "${_manifest}")
            message(FATAL_ERROR "Fiberish.Netstack manifest not found: ${_manifest}")
        endif()
        set(_cargo_target_dir "${CMAKE_CURRENT_BINARY_DIR}/fiberish-netstack")
        set(_release_dir "${_cargo_target_dir}/release")
        if(WIN32)
            set(_runtime_dll "${_release_dir}/fiberish_netstack.dll")
            if(MSVC)
                set(_cargo_import_library "${_release_dir}/fiberish_netstack.dll.lib")
            else()
                set(_cargo_import_library "${_release_dir}/libfiberish_netstack.dll.a")
            endif()
            list(APPEND _link_items "${_cargo_import_library}")
            list(APPEND _cargo_byproducts "${_runtime_dll}" "${_cargo_import_library}")
        elseif(APPLE)
            set(_cargo_library "${_release_dir}/libfiberish_netstack.dylib")
            list(APPEND _link_items "${_cargo_library}")
            list(APPEND _cargo_byproducts "${_cargo_library}")
            set(_rpath "${_release_dir}")
        else()
            set(_cargo_library "${_release_dir}/libfiberish_netstack.so")
            list(APPEND _link_items "${_cargo_library}")
            list(APPEND _cargo_byproducts "${_cargo_library}")
            set(_rpath "${_release_dir}")
        endif()
        if(NOT TARGET fibercpu_netstack_cargo)
            add_custom_target(fibercpu_netstack_cargo
                COMMAND "${FIBERCPU_NETSTACK_CARGO_EXECUTABLE}" build --locked --release
                        --manifest-path "${_manifest}" --lib --target-dir "${_cargo_target_dir}"
                COMMENT "Building Fiberish.Netstack Rust library for standalone libfibercpu executables"
                VERBATIM BYPRODUCTS ${_cargo_byproducts})
        endif()
        add_dependencies("${target}" fibercpu_netstack_cargo)
    endif()

    if(_static_link)
        if(WIN32)
            list(APPEND _link_items synchronization.lib)
        else()
            find_package(Threads REQUIRED)
            list(APPEND _link_items Threads::Threads ${CMAKE_DL_LIBS} m)
        endif()
    endif()

    target_link_libraries("${target}" PRIVATE ${_link_items})
    if(_rpath)
        set_property(TARGET "${target}" APPEND PROPERTY BUILD_RPATH "${_rpath}")
    endif()
    if(_runtime_dll)
        add_custom_command(TARGET "${target}" POST_BUILD
            COMMAND "${CMAKE_COMMAND}" -E copy_if_different "${_runtime_dll}" "$<TARGET_FILE_DIR:${target}>"
            VERBATIM)
    endif()
endfunction()
