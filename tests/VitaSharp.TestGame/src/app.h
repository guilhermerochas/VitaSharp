/*
 * UI helpers shared by the screens: pad input, progress frames, result lists, and the test entry points.
 */
#ifndef VSTEST_APP_H
#define VSTEST_APP_H

#include "common.h"
#include "results.h"

#include <psp2/ctrl.h>

#define COLOR_BACKGROUND 0xFF302018u
#define COLOR_TEXT 0xFFFFFFFFu
#define COLOR_DIM 0xFFB0B0B0u
#define COLOR_OK 0xFF40E040u
#define COLOR_FAIL 0xFF4040FFu
#define COLOR_SKIP 0xFF40E0E0u
#define COLOR_HIGHLIGHT 0xFF805020u

typedef struct PadState
{
    uint32_t held;
    uint32_t pressed;
    SceCtrlData raw;
} PadState;

/* Reads the pad (positive logic); pressed holds the buttons that went down since the last call. */
void app_read_pad(PadState *state);

/* Draws one frame with a title and a status line (used while checks run). */
void app_show_progress(const char *title, const char *message);

/* Draws the results of one area (or all when area is NULL) starting at a scroll offset. */
void app_draw_result_list(const char *area, int firstLine, float top);

/* Shows the results of an area until Circle is pressed (Up/Down scroll). */
void app_show_results_screen(const char *title, const char *area);

/*
 * Renders frames (so the system dialog can draw) while getStatus() reports RUNNING, up to timeoutSeconds.
 * Returns the last status.
 */
int app_run_dialog(const char *title, int (*getStatus)(void), int timeoutSeconds);

/* Test areas. */
void test_graphics_run(void);
/* Programmable blending of native-colour programs (test_graphics_fetch.c), run by test_graphics_run. */
void test_graphics_fetch_run(void);
/* The near plane and programs that write their own depth (test_graphics_near.c), run by test_graphics_run. */
void test_graphics_near_run(void);
/* One depth/stencil surface at two sizes, force-loaded (test_graphics_depthload.c), run by test_graphics_run. */
void test_graphics_depthload_run(void);
/* Scenes that sample their own depth surface (test_graphics_owndepth.c), run by test_graphics_run. */
void test_graphics_owndepth_run(void);
/* The facing register G16 of fragment programs (test_graphics_face.c), run by test_graphics_run. */
void test_graphics_face_run(void);
/* C10 iterated colour and C10 colour-instruction operands (test_graphics_c10.c), run by test_graphics_run. */
void test_graphics_c10_run(void);
/* Untextured fragment arithmetic (test_graphics_alu.c), run by test_graphics_run. */
void test_graphics_alu_run(void);
/* Colour instructions SOP2, SOP2M and SOP3 (test_graphics_sop.c), run by test_graphics_run. */
void test_graphics_sop_run(void);
/* Pixel-position global registers G23/G24/G43 (test_graphics_global.c), run by test_graphics_run. */
void test_graphics_global_run(void);
/* A stencil plane a fragment program stores to (test_graphics_stencilmem.c), run by test_graphics_run. */
void test_graphics_stencilmem_run(void);
/* Memory loads and stores of fragment programs and the index registers (test_graphics_memory.c), run by
 * test_graphics_run. */
void test_graphics_memory_run(void);
/* Draws that share some of their uniform buffers (test_graphics_uniformreuse.c), run by test_graphics_run. */
void test_graphics_uniformreuse_run(void);
/* Post-processing passes chained through regions of one target in one scene (test_graphics_chain.c), run by
 * test_graphics_run. */
void test_graphics_chain_run(void);
/* Scenes held behind the display whose static vertex buffer is reused and rewritten between and after their kicks
 * (test_graphics_held.c), run by test_graphics_run. */
void test_graphics_held_run(void);
/* Scenes recorded by three threads on three cores in turns (test_graphics_threads.c), run by test_graphics_run. */
void test_graphics_threads_run(void);
/* The per-draw binding setters (streams, uniform buffers, textures) between draws and their refused calls
 * (test_graphics_bindings.c), run by test_graphics_run. */
void test_graphics_bindings_run(void);
/* A target read as a texture of bytes and a texture read at the point coordinate (test_graphics_reads.c), run by
 * test_graphics_run. */
void test_graphics_reads_run(void);
/* Fragment programs released and created again every frame (test_graphics_programs.c), run by test_graphics_run. */
void test_graphics_programs_run(void);
/* A picture measured by the CPU, frame by frame (test_exposure.c): the area "exposure" of the automatic run. */
void test_exposure_run(void);
/* Visibility tests read by the CPU (test_visibility.c): the area "visibility" of the automatic run. */
void test_visibility_run(void);
void test_input_run(int timeoutSeconds);
/* As test_input_run, but the window also lasts until minFrames frames were presented (an automatic run feeds its steps by
 * frame number, so a busy host must get the frames, not lose them to the clock). */
void test_input_run_frames(int timeoutSeconds, int minFrames);
/* Primitive IDs of libsystemgesture (test_input_gesture.c), run by test_input_run. */
void test_input_gesture_run(void);
void test_input_live_screen(void);
void test_audio_run(void);
/* NGS routing (test_ngs.c), run by test_audio_run. */
void test_ngs_run(void);
/* A voice fed from a file behind three threads that take the three cores (test_ngs_deadline.c), run by test_ngs_run with
 * its NGS system, its master buss and its voice, routed to the master. */
void test_ngs_deadline_run(unsigned int system, unsigned int master, unsigned int voice);
void test_video_run(void);
void test_camera_run(void);
void test_files_run(void);
void test_dlc_run(void);
void test_threads_run(void);
void test_vfp_nan_run(void);
/* Guest registers kept across blocks, HLE calls and thread switches (test_jit_state.c), run by test_threads_run. */
void test_jit_state_run(void);
/* Runs of stores through one base register, before and after the program has a data abort handler (test_jit_state.c). */
void test_jit_state_store_groups(const char *check);
/* Code the program writes, runs and rewrites in executable memory (test_vm_code.c), run by test_threads_run. */
void test_vm_code_run(void);
/* Functions whose translation may come from an earlier run (test_code_store.c), run by test_threads_run. */
void test_code_store_run(void);
void test_system_run(bool withDialogs);
void test_perf_run(int seconds, bool interactive);
void test_bench_run(void);
void test_kplugin_run(void);
/* The GXM display queue with displayQueueMaxPendingCount 1 and 2: runs before the app initialises GXM. */
void test_display_queue_run(void);

/* The results table checks itself (src/test_results.c): run first, it empties the table. */
void test_results_table_run(void);

#endif
