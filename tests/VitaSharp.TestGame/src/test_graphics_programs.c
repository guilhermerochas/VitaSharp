/*
 * Fragment programs released to their last reference and created again, part of the gfx area.
 *
 * A game that streams its levels gives its programs back and makes them again for hours. Each frame here creates a
 * program from one registered id, draws with it, and releases it once the GPU is done; more frames than the emulator
 * waits between two clean-ups of what it keeps per program (256 presents).
 *   gxm_programs_recreated   every program was created and released without an error
 *   gxm_programs_draw        every one of them drew its colour
 *   gxm_programs_kept        neighbour: a program created before the loop and never released still draws after it
 */
#include "app.h"
#include "gfx.h"

#define AREA "gfx"
#define PROGRAMS_SIZE 32
#define PROGRAMS_FRAMES 300

extern const SceGxmProgram gxp_color_v;
extern const SceGxmProgram gxp_color_f;

static SceGxmFragmentProgram *create_program(SceGxmShaderPatcherId id, const SceGxmBlendInfo *blend)
{
    SceGxmFragmentProgram *program = NULL;
    int result = sceGxmShaderPatcherCreateFragmentProgram(gfx_shader_patcher(), id,
                                                          SCE_GXM_OUTPUT_REGISTER_FORMAT_UCHAR4,
                                                          SCE_GXM_MULTISAMPLE_NONE, blend, &gxp_color_v, &program);
    return result < 0 ? NULL : program;
}

/* A scene that fills the target with the colour through the program: true when the middle pixel has it. */
static bool draws_color(Offscreen *target, SceGxmFragmentProgram *program, uint32_t color)
{
    gfx_offscreen_begin(target);
    gfx_draw_rect_z_program(program, 0, 0, PROGRAMS_SIZE, PROGRAMS_SIZE, 0.5f, color);
    gfx_offscreen_end(target);
    return gfx_offscreen_pixel(target, PROGRAMS_SIZE / 2, PROGRAMS_SIZE / 2) == color;
}

void test_graphics_programs_run(void)
{
    Offscreen target;
    SceGxmShaderPatcherId id;
    if (!gfx_offscreen_create(&target, PROGRAMS_SIZE, PROGRAMS_SIZE, false))
    {
        result_check(AREA, "gxm_programs_recreated", false, "no target");
        return;
    }
    if (sceGxmShaderPatcherRegisterProgram(gfx_shader_patcher(), &gxp_color_f, &id) < 0)
    {
        result_check(AREA, "gxm_programs_recreated", false, "the program was not registered");
        gfx_offscreen_destroy(&target);
        return;
    }

    /* written out, "no blending" is another program than the kept one (NULL), so its last reference is the loop's */
    const SceGxmBlendInfo noBlending = {
        .colorMask = SCE_GXM_COLOR_MASK_ALL,
        .colorFunc = SCE_GXM_BLEND_FUNC_NONE,
        .alphaFunc = SCE_GXM_BLEND_FUNC_NONE,
        .colorSrc = SCE_GXM_BLEND_FACTOR_ONE,
        .colorDst = SCE_GXM_BLEND_FACTOR_ZERO,
        .alphaSrc = SCE_GXM_BLEND_FACTOR_ONE,
        .alphaDst = SCE_GXM_BLEND_FACTOR_ZERO,
    };
    SceGxmFragmentProgram *kept = create_program(id, NULL);
    int errors = kept == NULL ? 1 : 0;
    int wrong = 0;
    for (int frame = 0; frame < PROGRAMS_FRAMES; frame++)
    {
        SceGxmFragmentProgram *program = create_program(id, &noBlending);
        if (program == NULL)
        {
            errors++;
            continue;
        }
        wrong += draws_color(&target, program, RGBA(frame & 0xFF, 255 - (frame & 0xFF), 64, 255)) ? 0 : 1;
        if (sceGxmShaderPatcherReleaseFragmentProgram(gfx_shader_patcher(), program) < 0)
        {
            errors++;
        }
        gfx_frame_begin(RGBA(0, 0, 0, 255));
        gfx_frame_end();
    }
    result_check(AREA, "gxm_programs_recreated", errors == 0, "%d of %d failed", errors, PROGRAMS_FRAMES);
    result_check(AREA, "gxm_programs_draw", wrong == 0, "%d of %d drew another colour", wrong, PROGRAMS_FRAMES);
    result_check(AREA, "gxm_programs_kept", kept != NULL && draws_color(&target, kept, RGBA(10, 200, 30, 255)),
                 "the program created before the loop");
    gfx_offscreen_destroy(&target);
}
