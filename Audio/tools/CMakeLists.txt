# Listening and comparison tools (tools/tempo-compare/README.md).
add_executable(fa_tempo_render tempo-compare/fa_tempo_render.c)
target_link_libraries(fa_tempo_render PRIVATE fatzaudio)
target_compile_options(fa_tempo_render PRIVATE ${FA_WARNINGS})

# Runs the DJ mixer's setup check on a real rig (tools/mic-check/fa_mic_check.c).
add_executable(fa_mic_check mic-check/fa_mic_check.c)
target_link_libraries(fa_mic_check PRIVATE fatzaudio)
target_compile_options(fa_mic_check PRIVATE ${FA_WARNINGS})
if(MSVC)
    target_compile_definitions(fa_mic_check PRIVATE _CRT_SECURE_NO_WARNINGS)
endif()

# Render-ahead against decoding under load (tools/render-stress/README.md).
add_executable(fa_render_stress render-stress/fa_render_stress.c)
target_link_libraries(fa_render_stress PRIVATE fatzaudio)
target_compile_options(fa_render_stress PRIVATE ${FA_WARNINGS})
if(MSVC)
    target_compile_definitions(fa_render_stress PRIVATE _CRT_SECURE_NO_WARNINGS)
elseif(NOT WIN32)
    target_link_libraries(fa_render_stress PRIVATE Threads::Threads m)
endif()

# Time to the first audio of a song inside an archive (tools/archive-bench/README.md).
add_executable(fa_archive_bench archive-bench/fa_archive_bench.c)
target_link_libraries(fa_archive_bench PRIVATE fatzaudio)
target_compile_options(fa_archive_bench PRIVATE ${FA_WARNINGS})
if(MSVC)
    target_compile_definitions(fa_archive_bench PRIVATE _CRT_SECURE_NO_WARNINGS)
endif()
