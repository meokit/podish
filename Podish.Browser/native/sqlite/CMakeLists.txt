cmake_minimum_required(VERSION 3.24)
project(podish_sqlite C)
include(FetchContent)
FetchContent_Declare(sqlite_amalgamation
    URL https://www.sqlite.org/2025/sqlite-amalgamation-3500400.zip
    URL_HASH SHA256=1d3049dd0f830a025a53105fc79fd2ab9431aea99e137809d064d8ee8356b032
    DOWNLOAD_EXTRACT_TIMESTAMP TRUE)
FetchContent_MakeAvailable(sqlite_amalgamation)
add_library(sqlite3 STATIC
    "${sqlite_amalgamation_SOURCE_DIR}/sqlite3.c" opfs_vfs.c)
target_include_directories(sqlite3 PRIVATE "${sqlite_amalgamation_SOURCE_DIR}")
target_compile_definitions(sqlite3 PRIVATE SQLITE_THREADSAFE=0 SQLITE_OMIT_LOAD_EXTENSION
    SQLITE_TEMP_STORE=3 SQLITE_ENABLE_COLUMN_METADATA SQLITE_ENABLE_PREUPDATE_HOOK
    SQLITE_ENABLE_FTS5 SQLITE_ENABLE_RTREE)
target_compile_options(sqlite3 PRIVATE -O3 -pthread)
