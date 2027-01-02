// ==============================================================================
// CTS ZERO TRUST ENGINE - LINUX MULTI-MONITOR GPU DMA-BUF EGL & X11 CAPTURE SHIM
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cerrno>
#include <csignal>
#include <dirent.h>
#include <dlfcn.h>
#include <fcntl.h>
#include <poll.h>
#include <pty.h>
#include <sys/wait.h>
#include <termios.h>
#include <fstream>
#include <mutex>
#include <pwd.h>
#include <sstream>
#include <string>
#include <string_view>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>
#include <unordered_map>
#include <vector>

namespace {

// ------------------------------------------------------------------------------
// 1. SELF-CONTAINED LINUX LP64 C ABIS FOR RUNTIME DLOPEN (DRM, EGL, GLES2, X11)
// ------------------------------------------------------------------------------
struct CtsXImage {
    int width, height, xoffset, format;
    char* data;
    int byte_order, bitmap_unit, bitmap_bit_order, bitmap_pad, depth, bytes_per_line, bits_per_pixel;
    unsigned long red_mask, green_mask, blue_mask;
};

struct CtsXRRMonitorInfo {
    unsigned long name;
    int primary;
    int automatic;
    int noutput;
    int x;
    int y;
    int width;
    int height;
    int mwidth;
    int mheight;
    unsigned long* outputs;
};

using XErrorHandlerFn = int (*)(void*, void*);

struct X11Api {
    void* handle{nullptr};
    void* xrandr_handle{nullptr};
    int (*XInitThreads)(){nullptr};
    XErrorHandlerFn (*XSetErrorHandler)(XErrorHandlerFn){nullptr};
    void (*XSetAuthorization)(char*, int, char*, int){nullptr};
    void* (*XOpenDisplay)(const char*){nullptr};
    int (*XCloseDisplay)(void*){nullptr};
    int (*XDefaultScreen)(void*){nullptr};
    int (*XDisplayWidth)(void*, int){nullptr};
    int (*XDisplayHeight)(void*, int){nullptr};
    unsigned long (*XDefaultRootWindowSimple)(void*){nullptr};
    CtsXImage* (*XGetImage)(void*, unsigned long, int, int, unsigned int, unsigned int, unsigned long, int){nullptr};
    int (*XDestroyImage)(CtsXImage*){nullptr};
    CtsXRRMonitorInfo* (*XRRGetMonitors)(void*, unsigned long, int, int*){nullptr};
    void (*XRRFreeMonitors)(CtsXRRMonitorInfo*){nullptr};
};

struct CtsDrmModeRes {
    int count_fbs;
    std::uint32_t* fbs;
    int count_crtcs;
    std::uint32_t* crtcs;
    int count_connectors;
    std::uint32_t* connectors;
    int count_encoders;
    std::uint32_t* encoders;
    std::uint32_t min_width, max_width;
    std::uint32_t min_height, max_height;
};

struct CtsDrmModeModeInfo {
    std::uint32_t clock;
    std::uint16_t hdisplay, hsync_start, hsync_end, htotal, hskew;
    std::uint16_t vdisplay, vsync_start, vsync_end, vtotal, vscan;
    std::uint32_t vrefresh, flags, type;
    char name[32];
};

struct CtsDrmModeCrtc {
    std::uint32_t crtc_id, buffer_id;
    std::uint32_t x, y, width, height;
    int mode_valid;
    CtsDrmModeModeInfo mode;
    int gamma_size;
};

struct CtsDrmModeConnector {
    std::uint32_t connector_id;
    std::uint32_t encoder_id;
    std::uint32_t connector_type;
    std::uint32_t connector_type_id;
    std::uint32_t connection;
    std::uint32_t mmWidth, mmHeight;
    std::uint32_t subpixel;
    int count_modes;
    CtsDrmModeModeInfo* modes;
    int count_props;
    std::uint32_t* props;
    std::uint64_t* prop_values;
    int count_encoders;
    std::uint32_t* encoders;
};

struct CtsDrmModeEncoder {
    std::uint32_t encoder_id;
    std::uint32_t encoder_type;
    std::uint32_t crtc_id;
    std::uint32_t possible_crtcs;
    std::uint32_t possible_clones;
};

struct CtsDrmModePlaneRes {
    std::uint32_t count_planes;
    std::uint32_t* planes;
};

struct CtsDrmModePlane {
    std::uint32_t count_formats;
    std::uint32_t* formats;
    std::uint32_t plane_id, crtc_id, fb_id;
    std::uint32_t crtc_x, crtc_y, x, y;
    std::uint32_t possible_crtcs, gamma_size;
};

struct CtsDrmModeFB {
    std::uint32_t fb_id, width, height, pitch, bpp, depth, handle;
};

struct CtsDrmModeFB2 {
    std::uint32_t fb_id, width, height, pixel_format;
    std::uint64_t modifier;
    std::uint32_t flags;
    std::uint32_t handles[4];
    std::uint32_t pitches[4];
    std::uint32_t offsets[4];
};

struct CtsDrmModeMapDumb {
    std::uint32_t handle, pad;
    std::uint64_t offset;
};

struct CtsDrmGemClose {
    std::uint32_t handle;
    std::uint32_t pad;
};

constexpr unsigned long kDrmIoctlModeMapDumb = _IOWR('d', 0xB3, CtsDrmModeMapDumb);
constexpr unsigned long kDrmIoctlGemClose    = _IOW('d', 0x09, CtsDrmGemClose);
constexpr std::uint64_t kDrmFormatModInvalid = 0x00ffffffffffffffULL;

constexpr std::uint32_t fourcc_code(char a, char b, char c, char d) noexcept {
    return static_cast<std::uint32_t>(static_cast<std::uint8_t>(a)) |
           (static_cast<std::uint32_t>(static_cast<std::uint8_t>(b)) << 8U) |
           (static_cast<std::uint32_t>(static_cast<std::uint8_t>(c)) << 16U) |
           (static_cast<std::uint32_t>(static_cast<std::uint8_t>(d)) << 24U);
}

struct DrmApi {
    void* handle{nullptr};
    int (*SetClientCap)(int, std::uint64_t, std::uint64_t){nullptr};
    int (*DropMaster)(int){nullptr};
    int (*PrimeHandleToFD)(int, std::uint32_t, std::uint32_t, int*){nullptr};
    CtsDrmModeRes* (*GetResources)(int){nullptr};
    void (*FreeResources)(CtsDrmModeRes*){nullptr};
    CtsDrmModeCrtc* (*GetCrtc)(int, std::uint32_t){nullptr};
    void (*FreeCrtc)(CtsDrmModeCrtc*){nullptr};
    CtsDrmModeConnector* (*GetConnector)(int, std::uint32_t){nullptr};
    CtsDrmModeConnector* (*GetConnectorCurrent)(int, std::uint32_t){nullptr};
    void (*FreeConnector)(CtsDrmModeConnector*){nullptr};
    CtsDrmModeEncoder* (*GetEncoder)(int, std::uint32_t){nullptr};
    void (*FreeEncoder)(CtsDrmModeEncoder*){nullptr};
    CtsDrmModePlaneRes* (*GetPlaneResources)(int){nullptr};
    void (*FreePlaneResources)(CtsDrmModePlaneRes*){nullptr};
    CtsDrmModePlane* (*GetPlane)(int, std::uint32_t){nullptr};
    void (*FreePlane)(CtsDrmModePlane*){nullptr};
    CtsDrmModeFB* (*GetFB)(int, std::uint32_t){nullptr};
    void (*FreeFB)(CtsDrmModeFB*){nullptr};
    CtsDrmModeFB2* (*GetFB2)(int, std::uint32_t){nullptr};
    void (*FreeFB2)(CtsDrmModeFB2*){nullptr};
};

struct EglGlesApi {
    void* gbm_lib{nullptr};
    void* egl_lib{nullptr};
    void* gles_lib{nullptr};
    bool ready{false};

    void* (*gbm_create_device)(int){nullptr};
    void (*gbm_device_destroy)(void*){nullptr};

    void* (*eglGetProcAddress)(const char*){nullptr};
    void* (*eglGetDisplay)(void*){nullptr};
    unsigned int (*eglInitialize)(void*, int*, int*){nullptr};
    unsigned int (*eglTerminate)(void*){nullptr};
    unsigned int (*eglBindAPI)(unsigned int){nullptr};
    unsigned int (*eglChooseConfig)(void*, const int*, void**, int, int*){nullptr};
    void* (*eglCreateContext)(void*, void*, void*, const int*){nullptr};
    unsigned int (*eglDestroyContext)(void*, void*){nullptr};
    void* (*eglCreatePbufferSurface)(void*, void*, const int*){nullptr};
    unsigned int (*eglDestroySurface)(void*, void*){nullptr};
    unsigned int (*eglMakeCurrent)(void*, void*, void*, void*){nullptr};

    void* (*eglGetPlatformDisplayEXT)(unsigned int, void*, const int*){nullptr};
    void* (*eglCreateImageKHR)(void*, void*, unsigned int, void*, const int*){nullptr};
    unsigned int (*eglDestroyImageKHR)(void*, void*){nullptr};
    unsigned int (*eglQueryDevicesEXT)(int, void**, int*){nullptr};
    const char* (*eglQueryDeviceStringEXT)(void*, int){nullptr};

    void (*glGenTextures)(int, unsigned int*){nullptr};
    void (*glDeleteTextures)(int, const unsigned int*){nullptr};
    void (*glBindTexture)(unsigned int, unsigned int){nullptr};
    void (*glTexImage2D)(unsigned int, int, int, int, int, int, unsigned int, unsigned int, const void*){nullptr};
    void (*glTexParameteri)(unsigned int, unsigned int, int){nullptr};
    void (*glActiveTexture)(unsigned int){nullptr};
    void (*glGenFramebuffers)(int, unsigned int*){nullptr};
    void (*glDeleteFramebuffers)(int, const unsigned int*){nullptr};
    void (*glBindFramebuffer)(unsigned int, unsigned int){nullptr};
    void (*glFramebufferTexture2D)(unsigned int, unsigned int, unsigned int, unsigned int, int){nullptr};
    unsigned int (*glCheckFramebufferStatus)(unsigned int){nullptr};
    unsigned int (*glCreateShader)(unsigned int){nullptr};
    void (*glDeleteShader)(unsigned int){nullptr};
    void (*glShaderSource)(unsigned int, int, const char* const*, const int*){nullptr};
    void (*glCompileShader)(unsigned int){nullptr};
    void (*glGetShaderiv)(unsigned int, unsigned int, int*){nullptr};
    unsigned int (*glCreateProgram)(){nullptr};
    void (*glDeleteProgram)(unsigned int){nullptr};
    void (*glAttachShader)(unsigned int, unsigned int){nullptr};
    void (*glLinkProgram)(unsigned int){nullptr};
    void (*glGetProgramiv)(unsigned int, unsigned int, int*){nullptr};
    void (*glUseProgram)(unsigned int){nullptr};
    int (*glGetAttribLocation)(unsigned int, const char*){nullptr};
    int (*glGetUniformLocation)(unsigned int, const char*){nullptr};
    void (*glEnableVertexAttribArray)(unsigned int){nullptr};
    void (*glDisableVertexAttribArray)(unsigned int){nullptr};
    void (*glVertexAttribPointer)(unsigned int, int, unsigned int, unsigned char, int, const void*){nullptr};
    void (*glUniform1i)(int, int){nullptr};
    void (*glViewport)(int, int, int, int){nullptr};
    void (*glDrawArrays)(unsigned int, int, int){nullptr};
    void (*glFinish)(){nullptr};
    void (*glPixelStorei)(unsigned int, int){nullptr};
    void (*glReadPixels)(int, int, int, int, unsigned int, unsigned int, void*){nullptr};
    void (*glEGLImageTargetTexture2DOES)(unsigned int, void*){nullptr};
};

std::mutex g_shim_mtx;
X11Api g_x11{};
DrmApi g_drm{};
EglGlesApi g_gl{};
bool g_x11_probed = false;
bool g_drm_probed = false;
bool g_gl_probed  = false;
std::string g_last_diag = "unprobed";

int swallow_x11_error(void*, void*) noexcept { return 0; }

const X11Api* get_x11_locked() {
    if (!g_x11_probed) {
        g_x11_probed = true;
        void* h = ::dlopen("libX11.so.6", RTLD_NOW | RTLD_LOCAL);
        if (!h) h = ::dlopen("libX11.so", RTLD_NOW | RTLD_LOCAL);
        if (h) {
            g_x11.XInitThreads             = reinterpret_cast<decltype(g_x11.XInitThreads)>(::dlsym(h, "XInitThreads"));
            g_x11.XSetErrorHandler         = reinterpret_cast<decltype(g_x11.XSetErrorHandler)>(::dlsym(h, "XSetErrorHandler"));
            g_x11.XSetAuthorization        = reinterpret_cast<decltype(g_x11.XSetAuthorization)>(::dlsym(h, "XSetAuthorization"));
            g_x11.XOpenDisplay             = reinterpret_cast<decltype(g_x11.XOpenDisplay)>(::dlsym(h, "XOpenDisplay"));
            g_x11.XCloseDisplay            = reinterpret_cast<decltype(g_x11.XCloseDisplay)>(::dlsym(h, "XCloseDisplay"));
            g_x11.XDefaultScreen           = reinterpret_cast<decltype(g_x11.XDefaultScreen)>(::dlsym(h, "XDefaultScreen"));
            g_x11.XDisplayWidth            = reinterpret_cast<decltype(g_x11.XDisplayWidth)>(::dlsym(h, "XDisplayWidth"));
            g_x11.XDisplayHeight           = reinterpret_cast<decltype(g_x11.XDisplayHeight)>(::dlsym(h, "XDisplayHeight"));
            g_x11.XDefaultRootWindowSimple = reinterpret_cast<decltype(g_x11.XDefaultRootWindowSimple)>(::dlsym(h, "XDefaultRootWindow"));
            g_x11.XGetImage                = reinterpret_cast<decltype(g_x11.XGetImage)>(::dlsym(h, "XGetImage"));
            g_x11.XDestroyImage            = reinterpret_cast<decltype(g_x11.XDestroyImage)>(::dlsym(h, "XDestroyImage"));

            if (g_x11.XOpenDisplay && g_x11.XCloseDisplay && g_x11.XDefaultScreen &&
                g_x11.XDisplayWidth && g_x11.XDisplayHeight && g_x11.XDefaultRootWindowSimple &&
                g_x11.XGetImage && g_x11.XDestroyImage) {
                g_x11.handle = h;
                if (g_x11.XInitThreads) (void)g_x11.XInitThreads();
                if (g_x11.XSetErrorHandler) (void)g_x11.XSetErrorHandler(&swallow_x11_error);

                void* xrh = ::dlopen("libXrandr.so.2", RTLD_NOW | RTLD_LOCAL);
                if (!xrh) xrh = ::dlopen("libXrandr.so", RTLD_NOW | RTLD_LOCAL);
                if (xrh) {
                    g_x11.XRRGetMonitors  = reinterpret_cast<decltype(g_x11.XRRGetMonitors)>(::dlsym(xrh, "XRRGetMonitors"));
                    g_x11.XRRFreeMonitors = reinterpret_cast<decltype(g_x11.XRRFreeMonitors)>(::dlsym(xrh, "XRRFreeMonitors"));
                    if (g_x11.XRRGetMonitors && g_x11.XRRFreeMonitors) {
                        g_x11.xrandr_handle = xrh;
                    } else {
                        g_x11.XRRGetMonitors = nullptr;
                        g_x11.XRRFreeMonitors = nullptr;
                        ::dlclose(xrh);
                    }
                }
            } else {
                ::dlclose(h);
            }
        }
    }
    return g_x11.handle ? &g_x11 : nullptr;
}

const DrmApi* get_drm_locked() {
    if (!g_drm_probed) {
        g_drm_probed = true;
        void* h = ::dlopen("libdrm.so.2", RTLD_NOW | RTLD_LOCAL);
        if (!h) h = ::dlopen("libdrm.so", RTLD_NOW | RTLD_LOCAL);
        if (h) {
            g_drm.SetClientCap       = reinterpret_cast<decltype(g_drm.SetClientCap)>(::dlsym(h, "drmSetClientCap"));
            g_drm.DropMaster         = reinterpret_cast<decltype(g_drm.DropMaster)>(::dlsym(h, "drmDropMaster"));
            g_drm.PrimeHandleToFD    = reinterpret_cast<decltype(g_drm.PrimeHandleToFD)>(::dlsym(h, "drmPrimeHandleToFD"));
            g_drm.GetResources       = reinterpret_cast<decltype(g_drm.GetResources)>(::dlsym(h, "drmModeGetResources"));
            g_drm.FreeResources      = reinterpret_cast<decltype(g_drm.FreeResources)>(::dlsym(h, "drmModeFreeResources"));
            g_drm.GetCrtc            = reinterpret_cast<decltype(g_drm.GetCrtc)>(::dlsym(h, "drmModeGetCrtc"));
            g_drm.FreeCrtc           = reinterpret_cast<decltype(g_drm.FreeCrtc)>(::dlsym(h, "drmModeFreeCrtc"));
            g_drm.GetConnector        = reinterpret_cast<decltype(g_drm.GetConnector)>(::dlsym(h, "drmModeGetConnector"));
            g_drm.GetConnectorCurrent = reinterpret_cast<decltype(g_drm.GetConnectorCurrent)>(::dlsym(h, "drmModeGetConnectorCurrent"));
            g_drm.FreeConnector       = reinterpret_cast<decltype(g_drm.FreeConnector)>(::dlsym(h, "drmModeFreeConnector"));
            g_drm.GetEncoder         = reinterpret_cast<decltype(g_drm.GetEncoder)>(::dlsym(h, "drmModeGetEncoder"));
            g_drm.FreeEncoder        = reinterpret_cast<decltype(g_drm.FreeEncoder)>(::dlsym(h, "drmModeFreeEncoder"));
            g_drm.GetPlaneResources  = reinterpret_cast<decltype(g_drm.GetPlaneResources)>(::dlsym(h, "drmModeGetPlaneResources"));
            g_drm.FreePlaneResources = reinterpret_cast<decltype(g_drm.FreePlaneResources)>(::dlsym(h, "drmModeFreePlaneResources"));
            g_drm.GetPlane           = reinterpret_cast<decltype(g_drm.GetPlane)>(::dlsym(h, "drmModeGetPlane"));
            g_drm.FreePlane          = reinterpret_cast<decltype(g_drm.FreePlane)>(::dlsym(h, "drmModeFreePlane"));
            g_drm.GetFB              = reinterpret_cast<decltype(g_drm.GetFB)>(::dlsym(h, "drmModeGetFB"));
            g_drm.FreeFB             = reinterpret_cast<decltype(g_drm.FreeFB)>(::dlsym(h, "drmModeFreeFB"));
            g_drm.GetFB2             = reinterpret_cast<decltype(g_drm.GetFB2)>(::dlsym(h, "drmModeGetFB2"));
            g_drm.FreeFB2            = reinterpret_cast<decltype(g_drm.FreeFB2)>(::dlsym(h, "drmModeFreeFB2"));

            if (g_drm.GetResources && g_drm.FreeResources && g_drm.GetCrtc && g_drm.FreeCrtc &&
                g_drm.GetFB && g_drm.FreeFB) {
                g_drm.handle = h;
            } else {
                ::dlclose(h);
            }
        }
    }
    return g_drm.handle ? &g_drm : nullptr;
}

const EglGlesApi* get_egl_gles_locked() {
    if (!g_gl_probed) {
        g_gl_probed = true;
        g_gl.gbm_lib = ::dlopen("libgbm.so.1", RTLD_NOW | RTLD_LOCAL);
        if (!g_gl.gbm_lib) g_gl.gbm_lib = ::dlopen("libgbm.so", RTLD_NOW | RTLD_LOCAL);
        g_gl.egl_lib = ::dlopen("libEGL.so.1", RTLD_NOW | RTLD_LOCAL);
        if (!g_gl.egl_lib) g_gl.egl_lib = ::dlopen("libEGL.so", RTLD_NOW | RTLD_LOCAL);
        g_gl.gles_lib = ::dlopen("libGLESv2.so.2", RTLD_NOW | RTLD_LOCAL);
        if (!g_gl.gles_lib) g_gl.gles_lib = ::dlopen("libGLESv2.so", RTLD_NOW | RTLD_LOCAL);

        if (g_gl.gbm_lib) {
            g_gl.gbm_create_device  = reinterpret_cast<decltype(g_gl.gbm_create_device)>(::dlsym(g_gl.gbm_lib, "gbm_create_device"));
            g_gl.gbm_device_destroy = reinterpret_cast<decltype(g_gl.gbm_device_destroy)>(::dlsym(g_gl.gbm_lib, "gbm_device_destroy"));
        }

        if (g_gl.egl_lib && g_gl.gles_lib) {
            #define LOAD_EGL(sym) g_gl.sym = reinterpret_cast<decltype(g_gl.sym)>(::dlsym(g_gl.egl_lib, #sym))
            LOAD_EGL(eglGetProcAddress);
            LOAD_EGL(eglGetDisplay);
            LOAD_EGL(eglInitialize);
            LOAD_EGL(eglTerminate);
            LOAD_EGL(eglBindAPI);
            LOAD_EGL(eglChooseConfig);
            LOAD_EGL(eglCreateContext);
            LOAD_EGL(eglDestroyContext);
            LOAD_EGL(eglCreatePbufferSurface);
            LOAD_EGL(eglDestroySurface);
            LOAD_EGL(eglMakeCurrent);
            #undef LOAD_EGL

            #define LOAD_GL(sym) g_gl.sym = reinterpret_cast<decltype(g_gl.sym)>(::dlsym(g_gl.gles_lib, #sym))
            LOAD_GL(glGenTextures);
            LOAD_GL(glDeleteTextures);
            LOAD_GL(glBindTexture);
            LOAD_GL(glTexImage2D);
            LOAD_GL(glTexParameteri);
            LOAD_GL(glActiveTexture);
            LOAD_GL(glGenFramebuffers);
            LOAD_GL(glDeleteFramebuffers);
            LOAD_GL(glBindFramebuffer);
            LOAD_GL(glFramebufferTexture2D);
            LOAD_GL(glCheckFramebufferStatus);
            LOAD_GL(glCreateShader);
            LOAD_GL(glDeleteShader);
            LOAD_GL(glShaderSource);
            LOAD_GL(glCompileShader);
            LOAD_GL(glGetShaderiv);
            LOAD_GL(glCreateProgram);
            LOAD_GL(glDeleteProgram);
            LOAD_GL(glAttachShader);
            LOAD_GL(glLinkProgram);
            LOAD_GL(glGetProgramiv);
            LOAD_GL(glUseProgram);
            LOAD_GL(glGetAttribLocation);
            LOAD_GL(glGetUniformLocation);
            LOAD_GL(glEnableVertexAttribArray);
            LOAD_GL(glDisableVertexAttribArray);
            LOAD_GL(glVertexAttribPointer);
            LOAD_GL(glUniform1i);
            LOAD_GL(glViewport);
            LOAD_GL(glDrawArrays);
            LOAD_GL(glFinish);
            LOAD_GL(glPixelStorei);
            LOAD_GL(glReadPixels);
            #undef LOAD_GL

            if (g_gl.eglGetProcAddress) {
                g_gl.eglGetPlatformDisplayEXT     = reinterpret_cast<decltype(g_gl.eglGetPlatformDisplayEXT)>(g_gl.eglGetProcAddress("eglGetPlatformDisplayEXT"));
                g_gl.eglCreateImageKHR            = reinterpret_cast<decltype(g_gl.eglCreateImageKHR)>(g_gl.eglGetProcAddress("eglCreateImageKHR"));
                g_gl.eglDestroyImageKHR           = reinterpret_cast<decltype(g_gl.eglDestroyImageKHR)>(g_gl.eglGetProcAddress("eglDestroyImageKHR"));
                g_gl.eglQueryDevicesEXT           = reinterpret_cast<decltype(g_gl.eglQueryDevicesEXT)>(g_gl.eglGetProcAddress("eglQueryDevicesEXT"));
                g_gl.eglQueryDeviceStringEXT      = reinterpret_cast<decltype(g_gl.eglQueryDeviceStringEXT)>(g_gl.eglGetProcAddress("eglQueryDeviceStringEXT"));
                g_gl.glEGLImageTargetTexture2DOES = reinterpret_cast<decltype(g_gl.glEGLImageTargetTexture2DOES)>(g_gl.eglGetProcAddress("glEGLImageTargetTexture2DOES"));
            }

            g_gl.ready = g_gl.eglInitialize && g_gl.eglBindAPI && g_gl.eglCreateContext &&
                         g_gl.eglMakeCurrent && g_gl.eglCreateImageKHR && g_gl.eglDestroyImageKHR &&
                         g_gl.glEGLImageTargetTexture2DOES && g_gl.glReadPixels &&
                         g_gl.glCreateProgram && g_gl.glGenFramebuffers;
        }
    }
    return g_gl.ready ? &g_gl : nullptr;
}

// ------------------------------------------------------------------------------
// 2. PERSISTENT HEADLESS GPU DMA-BUF DETILER (THREAD-SAFE CONTEXT RELEASE)
// ------------------------------------------------------------------------------
struct EglCardDetiler {
    bool init_attempted{false};
    bool valid{false};
    int render_fd{-1};
    void* gbm_dev{nullptr};
    void* egl_dpy{nullptr};
    void* egl_ctx{nullptr};
    void* egl_surf{nullptr};
    unsigned int prog{0};
    int attr_pos{-1};
    int attr_uv{-1};
    int uni_tex{-1};
};

struct ScopedEglContextBind {
    const EglGlesApi* gl{nullptr};
    void* dpy{nullptr};
    bool active{false};

    ScopedEglContextBind(const EglGlesApi* api, const EglCardDetiler& dt) : gl(api), dpy(dt.egl_dpy) {
        if (gl && dpy && dt.egl_ctx) {
            active = (gl->eglMakeCurrent(dpy, dt.egl_surf, dt.egl_surf, dt.egl_ctx) != 0U);
        }
    }

    ~ScopedEglContextBind() {
        if (active && gl && dpy) {
            // Release EGL context from this thread so subsequent calls never hit EGL_BAD_ACCESS
            (void)gl->eglMakeCurrent(dpy, nullptr, nullptr, nullptr);
        }
    }
};

std::array<EglCardDetiler, 8> g_card_detilers{};

std::string resolve_render_node_for_card(int card_idx) {
    const std::string sys_dir = "/sys/class/drm/card" + std::to_string(card_idx) + "/device/drm";
    DIR* d = ::opendir(sys_dir.c_str());
    if (d != nullptr) {
        while (dirent* ent = ::readdir(d)) {
            const std::string n(ent->d_name);
            if (n.starts_with("renderD")) {
                ::closedir(d);
                return "/dev/dri/" + n;
            }
        }
        ::closedir(d);
    }
    return "";
}

unsigned int compile_gl_shader(const EglGlesApi* gl, unsigned int type, const char* src) {
    const unsigned int sh = gl->glCreateShader(type);
    if (sh == 0U) return 0U;
    gl->glShaderSource(sh, 1, &src, nullptr);
    gl->glCompileShader(sh);
    int ok = 0;
    gl->glGetShaderiv(sh, 0x8B81 /* GL_COMPILE_STATUS */, &ok);
    if (!ok) {
        gl->glDeleteShader(sh);
        return 0U;
    }
    return sh;
}

bool ensure_card_detiler_ready_locked(int card_idx) {
    if (card_idx < 0 || card_idx >= static_cast<int>(g_card_detilers.size())) return false;
    auto& dt = g_card_detilers[static_cast<std::size_t>(card_idx)];
    if (dt.init_attempted) return dt.valid;
    dt.init_attempted = true;

    const EglGlesApi* gl = get_egl_gles_locked();
    const DrmApi* drm = get_drm_locked();
    if (!gl || !drm) return false;

    const std::string card_path = "/dev/dri/card" + std::to_string(card_idx);
    const std::string render_path = resolve_render_node_for_card(card_idx);
    if (!render_path.empty()) {
        dt.render_fd = ::open(render_path.c_str(), O_RDWR | O_CLOEXEC);
    }
    if (dt.render_fd == -1) {
        dt.render_fd = ::open(card_path.c_str(), O_RDWR | O_CLOEXEC);
        if (dt.render_fd != -1 && drm->DropMaster) {
            (void)drm->DropMaster(dt.render_fd);
        }
    }
    if (dt.render_fd == -1) return false;

    if (gl->gbm_create_device) {
        dt.gbm_dev = gl->gbm_create_device(dt.render_fd);
        if (dt.gbm_dev) {
            if (gl->eglGetPlatformDisplayEXT) {
                dt.egl_dpy = gl->eglGetPlatformDisplayEXT(0x31D7U /* EGL_PLATFORM_GBM_KHR */, dt.gbm_dev, nullptr);
            }
            if (!dt.egl_dpy && gl->eglGetDisplay) {
                dt.egl_dpy = gl->eglGetDisplay(dt.gbm_dev);
            }
        }
    }

    if (!dt.egl_dpy && gl->eglQueryDevicesEXT && gl->eglQueryDeviceStringEXT && gl->eglGetPlatformDisplayEXT) {
        std::array<void*, 16> devs{};
        int num_devs = 0;
        if (gl->eglQueryDevicesEXT(16, devs.data(), &num_devs) && num_devs > 0) {
            for (int i = 0; i < num_devs; ++i) {
                const char* dfile = gl->eglQueryDeviceStringEXT(devs[static_cast<std::size_t>(i)], 0x3233);
                const char* rfile = gl->eglQueryDeviceStringEXT(devs[static_cast<std::size_t>(i)], 0x3377);
                if ((dfile && card_path == dfile) || (rfile && !render_path.empty() && render_path == rfile)) {
                    dt.egl_dpy = gl->eglGetPlatformDisplayEXT(0x313FU, devs[static_cast<std::size_t>(i)], nullptr);
                    if (dt.egl_dpy) break;
                }
            }
            if (!dt.egl_dpy) {
                dt.egl_dpy = gl->eglGetPlatformDisplayEXT(0x313FU, devs[0], nullptr);
            }
        }
    }

    if (!dt.egl_dpy) return false;
    int maj = 0, min = 0;
    if (!gl->eglInitialize(dt.egl_dpy, &maj, &min)) return false;
    if (!gl->eglBindAPI(0x30A0U /* EGL_OPENGL_ES_API */)) return false;

    const int ctx_attribs[] = {0x3098 /* EGL_CONTEXT_CLIENT_VERSION */, 2, 0x3038 /* EGL_NONE */};
    dt.egl_ctx = gl->eglCreateContext(dt.egl_dpy, nullptr, nullptr, ctx_attribs);

    if (!dt.egl_ctx && gl->eglChooseConfig) {
        void* cfg = nullptr;
        int ncfg = 0;
        const int cfg_attribs[] = {0x3040, 0x0004, 0x3033, 0x0001, 0x3038};
        if (gl->eglChooseConfig(dt.egl_dpy, cfg_attribs, &cfg, 1, &ncfg) && ncfg > 0) {
            dt.egl_ctx = gl->eglCreateContext(dt.egl_dpy, cfg, nullptr, ctx_attribs);
            if (dt.egl_ctx && gl->eglCreatePbufferSurface) {
                const int pb_attribs[] = {0x3057, 16, 0x3056, 16, 0x3038};
                dt.egl_surf = gl->eglCreatePbufferSurface(dt.egl_dpy, cfg, pb_attribs);
            }
        }
    }
    if (!dt.egl_ctx) return false;

    ScopedEglContextBind bind_guard(gl, dt);
    if (!bind_guard.active) return false;

    static constexpr const char* kVertSrc =
        "attribute vec2 aPos;\n"
        "attribute vec2 aUv;\n"
        "varying vec2 vUv;\n"
        "void main() { vUv = aUv; gl_Position = vec4(aPos, 0.0, 1.0); }\n";

    static constexpr const char* kFragSrc =
        "#extension GL_OES_EGL_image_external : require\n"
        "precision mediump float;\n"
        "varying vec2 vUv;\n"
        "uniform samplerExternalOES uTex;\n"
        "void main() { gl_FragColor = texture2D(uTex, vUv); }\n";

    const unsigned int vs = compile_gl_shader(gl, 0x8B31U, kVertSrc);
    const unsigned int fs = compile_gl_shader(gl, 0x8B30U, kFragSrc);
    if (vs == 0U || fs == 0U) {
        if (vs) gl->glDeleteShader(vs);
        if (fs) gl->glDeleteShader(fs);
        return false;
    }

    dt.prog = gl->glCreateProgram();
    gl->glAttachShader(dt.prog, vs);
    gl->glAttachShader(dt.prog, fs);
    gl->glLinkProgram(dt.prog);
    gl->glDeleteShader(vs);
    gl->glDeleteShader(fs);

    int linked = 0;
    gl->glGetProgramiv(dt.prog, 0x8B82U, &linked);
    if (!linked) return false;

    dt.attr_pos = gl->glGetAttribLocation(dt.prog, "aPos");
    dt.attr_uv  = gl->glGetAttribLocation(dt.prog, "aUv");
    dt.uni_tex  = gl->glGetUniformLocation(dt.prog, "uTex");
    dt.valid    = (dt.attr_pos >= 0 && dt.attr_uv >= 0 && dt.uni_tex >= 0);
    return dt.valid;
}

void close_unique_dma_fds(std::array<int, 4>& fds) noexcept {
    // drmPrimeHandleToFD returns the SAME fd integer when called multiple times
    // on the same GEM handle (e.g. AMD DCC / Intel CCS multi-planar modifiers).
    // Deduplicating prevents double-closing a live .NET socket fd!
    for (std::size_t i = 0; i < fds.size(); ++i) {
        const int fd = fds[i];
        if (fd < 0) continue;
        for (std::size_t j = i + 1U; j < fds.size(); ++j) {
            if (fds[j] == fd) {
                fds[j] = -1;
            }
        }
        (void)::close(fd);
        fds[i] = -1;
    }
}

bool detile_dmabuf_rect_into_canvas_locked(
    int card_idx,
    int scan_fd,
    const CtsDrmModeFB2& fb2,
    int src_x,
    int src_y,
    int src_w,
    int src_h,
    std::uint8_t* canvas_bgra,
    int canvas_w,
    int canvas_h,
    int dst_x,
    int dst_y,
    int dst_w,
    int dst_h)
{
    if (dst_w <= 0 || dst_h <= 0 || dst_x < 0 || dst_y < 0 ||
        dst_x + dst_w > canvas_w || dst_y + dst_h > canvas_h) {
        return false;
    }

    const DrmApi* drm = get_drm_locked();
    const EglGlesApi* gl = get_egl_gles_locked();
    if (!drm || !drm->PrimeHandleToFD || !gl || !ensure_card_detiler_ready_locked(card_idx)) {
        return false;
    }

    auto& dt = g_card_detilers[static_cast<std::size_t>(card_idx)];
    ScopedEglContextBind bind_guard(gl, dt);
    if (!bind_guard.active) {
        return false;
    }

    int plane_count = 0;
    std::array<int, 4> dma_fds{-1, -1, -1, -1};
    for (int p = 0; p < 4; ++p) {
        if (fb2.handles[p] == 0U && fb2.pitches[p] == 0U) break;
        const std::uint32_t h = (fb2.handles[p] != 0U) ? fb2.handles[p] : fb2.handles[0];
        if (drm->PrimeHandleToFD(scan_fd, h, O_CLOEXEC, &dma_fds[static_cast<std::size_t>(p)]) != 0 ||
            dma_fds[static_cast<std::size_t>(p)] < 0) {
            close_unique_dma_fds(dma_fds);
            return false;
        }
        ++plane_count;
    }
    if (plane_count == 0) return false;

    auto build_attribs = [&](bool include_modifiers) {
        static constexpr int kFdKey[4]    = {0x3272, 0x3275, 0x3278, 0x3440};
        static constexpr int kOffKey[4]   = {0x3273, 0x3276, 0x3279, 0x3441};
        static constexpr int kPitchKey[4] = {0x3274, 0x3277, 0x327A, 0x3442};
        static constexpr int kModLoKey[4] = {0x3443, 0x3445, 0x3447, 0x3449};
        static constexpr int kModHiKey[4] = {0x3444, 0x3446, 0x3448, 0x344A};

        std::vector<int> a;
        a.reserve(36);
        a.push_back(0x3057); a.push_back(static_cast<int>(fb2.width));
        a.push_back(0x3056); a.push_back(static_cast<int>(fb2.height));
        a.push_back(0x3271); a.push_back(static_cast<int>(fb2.pixel_format));

        for (int p = 0; p < plane_count; ++p) {
            a.push_back(kFdKey[p]);    a.push_back(dma_fds[static_cast<std::size_t>(p)]);
            a.push_back(kOffKey[p]);   a.push_back(static_cast<int>(fb2.offsets[p]));
            a.push_back(kPitchKey[p]); a.push_back(static_cast<int>(fb2.pitches[p]));
            if (include_modifiers) {
                a.push_back(kModLoKey[p]); a.push_back(static_cast<int>(fb2.modifier & 0xFFFFFFFFULL));
                a.push_back(kModHiKey[p]); a.push_back(static_cast<int>((fb2.modifier >> 32U) & 0xFFFFFFFFULL));
            }
        }
        a.push_back(0x3038);
        return a;
    };

    const bool has_explicit_mod = ((fb2.flags & 0x2U) != 0U) && (fb2.modifier != kDrmFormatModInvalid);
    void* egl_img = nullptr;
    if (has_explicit_mod) {
        const auto attribs_mod = build_attribs(true);
        egl_img = gl->eglCreateImageKHR(dt.egl_dpy, nullptr, 0x3270U, nullptr, attribs_mod.data());
    }
    if (!egl_img) {
        const auto attribs_nomod = build_attribs(false);
        egl_img = gl->eglCreateImageKHR(dt.egl_dpy, nullptr, 0x3270U, nullptr, attribs_nomod.data());
    }

    close_unique_dma_fds(dma_fds);
    if (!egl_img) return false;

    unsigned int ext_tex = 0, dst_tex = 0, fbo = 0;
    gl->glGenTextures(1, &ext_tex);
    gl->glBindTexture(0x8D65U, ext_tex);
    gl->glTexParameteri(0x8D65U, 0x2801U, 0x2601);
    gl->glTexParameteri(0x8D65U, 0x2800U, 0x2601);
    gl->glTexParameteri(0x8D65U, 0x2802U, 0x812F);
    gl->glTexParameteri(0x8D65U, 0x2803U, 0x812F);
    gl->glEGLImageTargetTexture2DOES(0x8D65U, egl_img);

    gl->glGenTextures(1, &dst_tex);
    gl->glBindTexture(0x0DE1U, dst_tex);
    gl->glTexImage2D(0x0DE1U, 0, 0x1908, dst_w, dst_h, 0, 0x1908, 0x1401U, nullptr);

    gl->glGenFramebuffers(1, &fbo);
    gl->glBindFramebuffer(0x8D40U, fbo);
    gl->glFramebufferTexture2D(0x8D40U, 0x8CE0U, 0x0DE1U, dst_tex, 0);

    bool ok = false;
    if (gl->glCheckFramebufferStatus(0x8D40U) == 0x8CD5U) {
        const float u0 = std::clamp(static_cast<float>(src_x) / static_cast<float>(fb2.width), 0.0f, 1.0f);
        const float v0 = std::clamp(static_cast<float>(src_y) / static_cast<float>(fb2.height), 0.0f, 1.0f);
        const float u1 = std::clamp(static_cast<float>(src_x + src_w) / static_cast<float>(fb2.width), 0.0f, 1.0f);
        const float v1 = std::clamp(static_cast<float>(src_y + src_h) / static_cast<float>(fb2.height), 0.0f, 1.0f);

        gl->glViewport(0, 0, dst_w, dst_h);
        gl->glUseProgram(dt.prog);
        gl->glActiveTexture(0x84C0U);
        gl->glBindTexture(0x8D65U, ext_tex);
        gl->glUniform1i(dt.uni_tex, 0);

        const float quad[16] = {
            -1.0f, -1.0f,  u0, v0,
             1.0f, -1.0f,  u1, v0,
            -1.0f,  1.0f,  u0, v1,
             1.0f,  1.0f,  u1, v1
        };

        gl->glEnableVertexAttribArray(static_cast<unsigned int>(dt.attr_pos));
        gl->glEnableVertexAttribArray(static_cast<unsigned int>(dt.attr_uv));
        gl->glVertexAttribPointer(static_cast<unsigned int>(dt.attr_pos), 2, 0x1406U, 0, 16, quad);
        gl->glVertexAttribPointer(static_cast<unsigned int>(dt.attr_uv),  2, 0x1406U, 0, 16, quad + 2);
        gl->glDrawArrays(0x0005U, 0, 4);
        gl->glDisableVertexAttribArray(static_cast<unsigned int>(dt.attr_pos));
        gl->glDisableVertexAttribArray(static_cast<unsigned int>(dt.attr_uv));

        std::vector<std::uint8_t> tmp_rgba(static_cast<std::size_t>(dst_w) * dst_h * 4U);
        gl->glPixelStorei(0x0D05U, 4);
        gl->glFinish();
        gl->glReadPixels(0, 0, dst_w, dst_h, 0x1908U, 0x1401U, tmp_rgba.data());

        for (int row = 0; row < dst_h; ++row) {
            const std::uint8_t* srow = tmp_rgba.data() + static_cast<std::size_t>(row) * dst_w * 4U;
            std::uint8_t* drow = canvas_bgra +
                (static_cast<std::size_t>(dst_y + row) * canvas_w + static_cast<std::size_t>(dst_x)) * 4U;
            for (int col = 0; col < dst_w; ++col) {
                drow[col * 4 + 0] = srow[col * 4 + 2]; // B
                drow[col * 4 + 1] = srow[col * 4 + 1]; // G
                drow[col * 4 + 2] = srow[col * 4 + 0]; // R
                drow[col * 4 + 3] = 255U;
            }
        }
        ok = true;
    }

    gl->glBindFramebuffer(0x8D40U, 0);
    gl->glDeleteFramebuffers(1, &fbo);
    gl->glDeleteTextures(1, &dst_tex);
    gl->glDeleteTextures(1, &ext_tex);
    gl->eglDestroyImageKHR(dt.egl_dpy, egl_img);
    return ok;
}

bool linear_drm_rect_into_canvas_locked(
    int scan_fd,
    const CtsDrmModeFB2& fb2,
    int src_x,
    int src_y,
    int src_w,
    int src_h,
    std::uint8_t* canvas_bgra,
    int canvas_w,
    int canvas_h,
    int dst_x,
    int dst_y,
    int dst_w,
    int dst_h)
{
    if ((fb2.modifier != 0ULL && fb2.modifier != kDrmFormatModInvalid) ||
        fb2.pitches[0] < fb2.width * 4U ||
        dst_w <= 0 || dst_h <= 0 || dst_x < 0 || dst_y < 0 ||
        dst_x + dst_w > canvas_w || dst_y + dst_h > canvas_h) {
        return false;
    }

    CtsDrmModeMapDumb mreq{};
    mreq.handle = fb2.handles[0];
    if (::ioctl(scan_fd, kDrmIoctlModeMapDumb, &mreq) != 0) return false;

    const std::size_t map_bytes = static_cast<std::size_t>(fb2.pitches[0]) * fb2.height;
    void* mapped = ::mmap(nullptr, map_bytes, PROT_READ, MAP_SHARED, scan_fd, static_cast<off_t>(mreq.offset));
    if (mapped == MAP_FAILED) return false;

    const bool swap_rb = (fb2.pixel_format == fourcc_code('X', 'B', '2', '4') ||
                          fb2.pixel_format == fourcc_code('A', 'B', '2', '4'));
    const auto* src_base = static_cast<const std::uint8_t*>(mapped);

    for (int dy = 0; dy < dst_h; ++dy) {
        const int sy = std::clamp(src_y + static_cast<int>((static_cast<std::int64_t>(dy) * src_h) / dst_h),
                                  0, static_cast<int>(fb2.height) - 1);
        const std::uint8_t* srow = src_base + static_cast<std::size_t>(sy) * fb2.pitches[0];
        std::uint8_t* drow = canvas_bgra +
            (static_cast<std::size_t>(dst_y + dy) * canvas_w + static_cast<std::size_t>(dst_x)) * 4U;

        for (int dx = 0; dx < dst_w; ++dx) {
            const int sx = std::clamp(src_x + static_cast<int>((static_cast<std::int64_t>(dx) * src_w) / dst_w),
                                      0, static_cast<int>(fb2.width) - 1);
            const std::uint8_t* p = srow + static_cast<std::size_t>(sx) * 4U;
            drow[dx * 4 + 0] = swap_rb ? p[2] : p[0];
            drow[dx * 4 + 1] = p[1];
            drow[dx * 4 + 2] = swap_rb ? p[0] : p[2];
            drow[dx * 4 + 3] = 255U;
        }
    }

    (void)::munmap(mapped, map_bytes);
    return true;
}

// ------------------------------------------------------------------------------
// 3. SESSION, THREAD-SAFE XAUTH COOKIE PARSER & MULTI-MONITOR DRM TOPOLOGY
// ------------------------------------------------------------------------------
std::string json_escape(std::string_view sv) {
    std::string out;
    out.reserve(sv.size() + 8U);
    for (char ch : sv) {
        const auto uc = static_cast<unsigned char>(ch);
        if (ch == '"') out += "\\\"";
        else if (ch == '\\') out += "\\\\";
        else if (ch == '\n') out += "\\n";
        else if (ch == '\r') out += "\\r";
        else if (uc >= 0x20U && uc != 0x7FU) out.push_back(ch);
    }
    return out;
}

std::string read_small_file_trimmed(const std::string& path) {
    std::ifstream in(path);
    if (!in.is_open()) return "";
    std::string line;
    std::getline(in, line);
    while (!line.empty() && (line.back() == '\n' || line.back() == '\r' || line.back() == ' ')) {
        line.pop_back();
    }
    return line;
}

std::string format_drm_connector_name(std::uint32_t type, std::uint32_t type_id) {
    static constexpr std::array<const char*, 21> kNames = {
        "Unknown", "VGA", "DVI-I", "DVI-D", "DVI-A", "Composite", "SVIDEO",
        "LVDS", "Component", "DIN", "DP", "HDMI-A", "HDMI-B", "TV",
        "eDP", "Virtual", "DSI", "DPI", "Writeback", "SPI", "USB"
    };
    const char* pfx = (type < kNames.size()) ? kNames[type] : "Display";
    return std::string(pfx) + "-" + std::to_string(type_id);
}

struct LinuxSessionEntry {
    std::string id, user, seat, type, session_class, display, home_dir, xauthority;
    int uid{-1};
    bool active{false};
};

struct DiscoveredMonitor {
    int id{1};
    int card_idx{-1};
    int card_fd{-1};
    std::uint32_t crtc_id{0};
    std::string name;
    int src_x{0}, src_y{0}, src_w{0}, src_h{0};
    int logical_x{0}, logical_y{0}, logical_w{0}, logical_h{0};
    bool primary{false};
    CtsDrmModeFB2 fb2{};
};

// Reads the first MIT-MAGIC-COOKIE-1 record from a binary .Xauthority file
// without calling setenv()/unsetenv() inside the multi-threaded .NET process.
bool try_read_xauth_cookie(const std::string& path, std::string& out_name, std::vector<char>& out_cookie) {
    const int fd = ::open(path.c_str(), O_RDONLY | O_CLOEXEC);
    if (fd == -1) return false;

    std::vector<std::uint8_t> buf(8192);
    const ssize_t n = ::read(fd, buf.data(), buf.size());
    (void)::close(fd);
    if (n <= 12) return false;

    const auto total = static_cast<std::size_t>(n);
    std::size_t pos = 0;
    auto read_u16 = [&](std::uint16_t& v) -> bool {
        if (pos + 2U > total) return false;
        v = static_cast<std::uint16_t>((static_cast<std::uint16_t>(buf[pos]) << 8U) | buf[pos + 1U]);
        pos += 2U;
        return true;
    };
    auto read_str = [&](std::string& s) -> bool {
        std::uint16_t len = 0;
        if (!read_u16(len) || pos + len > total) return false;
        s.assign(reinterpret_cast<const char*>(buf.data() + pos), len);
        pos += len;
        return true;
    };

    while (pos < total) {
        std::uint16_t family = 0;
        std::string addr, num, name, data;
        if (!read_u16(family) || !read_str(addr) || !read_str(num) || !read_str(name) || !read_str(data)) {
            break;
        }
        if (name == "MIT-MAGIC-COOKIE-1" && !data.empty()) {
            out_name = name;
            out_cookie.assign(data.begin(), data.end());
            return true;
        }
    }
    return false;
}

std::vector<LinuxSessionEntry> discover_sessions() {
    std::vector<LinuxSessionEntry> out;
    for (const char* sess_dir : {"/run/systemd/sessions", "/run/elogind/sessions"}) {
        DIR* dir = ::opendir(sess_dir);
        if (!dir) continue;

        while (dirent* ent = ::readdir(dir)) {
            if (ent->d_name[0] == '.') continue;
            const std::string sname(ent->d_name);
            if (sname.ends_with(".ref")) continue;
            if (std::any_of(out.begin(), out.end(), [&](const auto& e) { return e.id == sname; })) continue;

            std::ifstream in(std::string(sess_dir) + "/" + sname);
            if (!in.is_open()) continue;

            LinuxSessionEntry s;
            s.id = sname;
            std::string line;
            while (std::getline(in, line)) {
                if (line.empty() || line[0] == '#') continue;
                const auto eq = line.find('=');
                if (eq == std::string::npos) continue;
                const std::string k = line.substr(0, eq);
                const std::string v = line.substr(eq + 1);
                if (k == "USER") s.user = v;
                else if (k == "UID") { try { s.uid = std::stoi(v); } catch (...) {} }
                else if (k == "SEAT") s.seat = v;
                else if (k == "TYPE") s.type = v;
                else if (k == "CLASS") s.session_class = v;
                else if (k == "DISPLAY") s.display = v;
                else if (k == "ACTIVE") s.active = (v == "1" || v == "yes");
                else if (k == "STATE" && v == "active") s.active = true;
            }

            if (!s.user.empty()) {
                passwd pw{};
                passwd* res = nullptr;
                std::array<char, 4096> buf{};
                if (::getpwnam_r(s.user.c_str(), &pw, buf.data(), buf.size(), &res) == 0 && res && pw.pw_dir) {
                    s.home_dir = pw.pw_dir;
                    if (::access((s.home_dir + "/.Xauthority").c_str(), R_OK) == 0) {
                        s.xauthority = s.home_dir + "/.Xauthority";
                    }
                }
                out.push_back(std::move(s));
            }
        }
        ::closedir(dir);
    }

    std::sort(out.begin(), out.end(), [](const LinuxSessionEntry& a, const LinuxSessionEntry& b) {
        if (a.active != b.active) return a.active > b.active;
        return a.id < b.id;
    });
    return out;
}

bool rects_overlap(int ax, int ay, int aw, int ah, int bx, int by, int bw, int bh) noexcept {
    const int ix0 = std::max(ax, bx);
    const int iy0 = std::max(ay, by);
    const int ix1 = std::min(ax + aw, bx + bw);
    const int iy1 = std::min(ay + ah, by + bh);
    return (ix1 - ix0) > 8 && (iy1 - iy0) > 8;
}

void normalise_and_pack_monitor_layout(std::vector<DiscoveredMonitor>& monitors) {
    if (monitors.empty()) return;

    std::sort(monitors.begin(), monitors.end(), [](const DiscoveredMonitor& a, const DiscoveredMonitor& b) {
        if (a.logical_x != b.logical_x) return a.logical_x < b.logical_x;
        if (a.logical_y != b.logical_y) return a.logical_y < b.logical_y;
        return a.name < b.name;
    });

    bool any_overlap = false;
    for (std::size_t i = 0; i < monitors.size() && !any_overlap; ++i) {
        for (std::size_t j = i + 1; j < monitors.size(); ++j) {
            if (rects_overlap(monitors[i].logical_x, monitors[i].logical_y, monitors[i].logical_w, monitors[i].logical_h,
                              monitors[j].logical_x, monitors[j].logical_y, monitors[j].logical_w, monitors[j].logical_h)) {
                any_overlap = true;
                break;
            }
        }
    }

    if (any_overlap) {
        int running_x = 0;
        for (auto& m : monitors) {
            m.logical_x = running_x;
            m.logical_y = 0;
            running_x += m.logical_w;
        }
    }

    int min_x = monitors[0].logical_x;
    int min_y = monitors[0].logical_y;
    for (const auto& m : monitors) {
        min_x = std::min(min_x, m.logical_x);
        min_y = std::min(min_y, m.logical_y);
    }

    for (std::size_t i = 0; i < monitors.size(); ++i) {
        monitors[i].id = static_cast<int>(i) + 1;
        monitors[i].logical_x -= min_x;
        monitors[i].logical_y -= min_y;
        monitors[i].primary = (i == 0U);
    }
}

std::array<int, 8> g_persistent_card_fds{-1, -1, -1, -1, -1, -1, -1, -1};

int get_or_open_persistent_card_fd_locked(const DrmApi* drm, int card_idx) {
    int fd = g_persistent_card_fds[static_cast<std::size_t>(card_idx)];
    if (fd >= 0) return fd;

    const std::string card_path = "/dev/dri/card" + std::to_string(card_idx);
    fd = ::open(card_path.c_str(), O_RDWR | O_CLOEXEC | O_NONBLOCK);
    if (fd == -1) return -1;

    if (drm->DropMaster) (void)drm->DropMaster(fd);
    if (drm->SetClientCap) (void)drm->SetClientCap(fd, 2ULL /* UNIVERSAL_PLANES */, 1ULL);
    g_persistent_card_fds[static_cast<std::size_t>(card_idx)] = fd;
    return fd;
}

struct ScopedDrmFleet {
    std::vector<DiscoveredMonitor> monitors;

    ~ScopedDrmFleet() {
        // Release fresh GEM buffer-object handles created by GetFB/GetFB2 without closing persistent card FDs
        std::vector<std::pair<int, std::uint32_t>> closed;
        closed.reserve(monitors.size() * 2U);
        for (const auto& m : monitors) {
            if (m.card_fd < 0) continue;
            for (std::uint32_t h : m.fb2.handles) {
                if (h == 0U) continue;
                const auto key = std::make_pair(m.card_fd, h);
                if (std::find(closed.begin(), closed.end(), key) == closed.end()) {
                    closed.push_back(key);
                    CtsDrmGemClose req{h, 0U};
                    (void)::ioctl(m.card_fd, kDrmIoctlGemClose, &req);
                }
            }
        }
    }
};

void enumerate_drm_monitors_locked(ScopedDrmFleet& out_fleet) {
    const DrmApi* drm = get_drm_locked();
    if (!drm) return;

    const auto get_conn_fn = drm->GetConnectorCurrent ? drm->GetConnectorCurrent : drm->GetConnector;

    for (int card_idx = 0; card_idx < 8; ++card_idx) {
        const int fd = get_or_open_persistent_card_fd_locked(drm, card_idx);
        if (fd == -1) continue;

        CtsDrmModeRes* res = drm->GetResources(fd);
        if (!res) {
            (void)::close(fd);
            g_persistent_card_fds[static_cast<std::size_t>(card_idx)] = -1;
            continue;
        }

        std::unordered_map<std::uint32_t, std::string> crtc_names;
        if (get_conn_fn && drm->FreeConnector && drm->GetEncoder && drm->FreeEncoder) {
            for (int ki = 0; ki < res->count_connectors; ++ki) {
                // Uses drmModeGetConnectorCurrent so we never trigger a 3s I2C/DDC EDID lock against meshagent
                CtsDrmModeConnector* conn = get_conn_fn(fd, res->connectors[ki]);
                if (!conn) continue;
                if (conn->connection == 1U && conn->encoder_id != 0U) {
                    if (CtsDrmModeEncoder* enc = drm->GetEncoder(fd, conn->encoder_id)) {
                        if (enc->crtc_id != 0U && !crtc_names.contains(enc->crtc_id)) {
                            crtc_names[enc->crtc_id] = format_drm_connector_name(
                                conn->connector_type, conn->connector_type_id);
                        }
                        drm->FreeEncoder(enc);
                    }
                }
                drm->FreeConnector(conn);
            }
        }

        bool card_used = false;
        for (int ci = 0; ci < res->count_crtcs; ++ci) {
            CtsDrmModeCrtc* crtc = drm->GetCrtc(fd, res->crtcs[ci]);
            if (!crtc) continue;

            if (crtc->mode_valid && crtc->width > 0U && crtc->height > 0U) {
                std::uint32_t fb_id = crtc->buffer_id;

                if (fb_id == 0U && drm->GetPlaneResources && drm->FreePlaneResources && drm->GetPlane && drm->FreePlane) {
                    std::uint64_t best_area = 0ULL;
                    if (CtsDrmModePlaneRes* pres = drm->GetPlaneResources(fd)) {
                        for (std::uint32_t pi = 0; pi < pres->count_planes; ++pi) {
                            if (CtsDrmModePlane* pl = drm->GetPlane(fd, pres->planes[pi])) {
                                if (pl->crtc_id == crtc->crtc_id && pl->fb_id != 0U) {
                                    std::uint32_t pw = 0U, ph = 0U;
                                    if (drm->GetFB2) {
                                        if (CtsDrmModeFB2* pfb = drm->GetFB2(fd, pl->fb_id)) {
                                            pw = pfb->width; ph = pfb->height;
                                            drm->FreeFB2(pfb);
                                        }
                                    } else if (CtsDrmModeFB* pfb1 = drm->GetFB(fd, pl->fb_id)) {
                                        pw = pfb1->width; ph = pfb1->height;
                                        drm->FreeFB(pfb1);
                                    }
                                    const std::uint64_t area = static_cast<std::uint64_t>(pw) * ph;
                                    if (pw >= crtc->width / 2U && ph >= crtc->height / 2U && area > best_area) {
                                        best_area = area;
                                        fb_id = pl->fb_id;
                                    }
                                }
                                drm->FreePlane(pl);
                            }
                        }
                        drm->FreePlaneResources(pres);
                    }
                }

                if (fb_id != 0U) {
                    CtsDrmModeFB2 synth_fb2{};
                    bool have_fb2 = false;
                    if (drm->GetFB2 && drm->FreeFB2) {
                        if (CtsDrmModeFB2* fb2 = drm->GetFB2(fd, fb_id)) {
                            synth_fb2 = *fb2;
                            have_fb2 = (synth_fb2.handles[0] != 0U && synth_fb2.width > 0U && synth_fb2.height > 0U);
                            drm->FreeFB2(fb2);
                        }
                    }
                    if (!have_fb2) {
                        if (CtsDrmModeFB* fb1 = drm->GetFB(fd, fb_id)) {
                            if (fb1->handle != 0U && fb1->bpp == 32U && fb1->width > 0U && fb1->height > 0U) {
                                synth_fb2.fb_id = fb1->fb_id;
                                synth_fb2.width = fb1->width;
                                synth_fb2.height = fb1->height;
                                synth_fb2.pixel_format = fourcc_code('X', 'R', '2', '4');
                                synth_fb2.modifier = kDrmFormatModInvalid;
                                synth_fb2.handles[0] = fb1->handle;
                                synth_fb2.pitches[0] = fb1->pitch;
                                have_fb2 = true;
                            }
                            drm->FreeFB(fb1);
                        }
                    }

                    if (have_fb2) {
                        DiscoveredMonitor m;
                        m.card_idx = card_idx;
                        m.card_fd  = fd;
                        m.crtc_id  = crtc->crtc_id;
                        auto nit = crtc_names.find(crtc->crtc_id);
                        m.name = (nit != crtc_names.end())
                            ? nit->second
                            : ("Display-" + std::to_string(out_fleet.monitors.size() + 1U));

                        const int cw = static_cast<int>(crtc->width);
                        const int ch = static_cast<int>(crtc->height);
                        const int cx = static_cast<int>(crtc->x);
                        const int cy = static_cast<int>(crtc->y);

                        if ((static_cast<int>(synth_fb2.width) > cw || static_cast<int>(synth_fb2.height) > ch) &&
                            cx + cw <= static_cast<int>(synth_fb2.width) &&
                            cy + ch <= static_cast<int>(synth_fb2.height)) {
                            m.src_x = cx;
                            m.src_y = cy;
                            m.src_w = cw;
                            m.src_h = ch;
                        } else {
                            m.src_x = 0;
                            m.src_y = 0;
                            m.src_w = static_cast<int>(synth_fb2.width);
                            m.src_h = static_cast<int>(synth_fb2.height);
                        }

                        m.logical_x = cx;
                        m.logical_y = cy;
                        m.logical_w = cw;
                        m.logical_h = ch;
                        m.fb2       = synth_fb2;

                        out_fleet.monitors.push_back(std::move(m));
                        card_used = true;
                    }
                }
            }
            drm->FreeCrtc(crtc);
        }

        (void)card_used;
        drm->FreeResources(res);
    }

    if (!out_fleet.monitors.empty()) {
        normalise_and_pack_monitor_layout(out_fleet.monitors);
    }
}

std::string map_pci_vendor(std::string_view hex_id) {
    if (hex_id == "0x8086") return "Intel";
    if (hex_id == "0x1002") return "AMD";
    if (hex_id == "0x10de") return "NVIDIA";
    if (hex_id == "0x1af4") return "VirtIO-GPU";
    if (hex_id == "0x1234") return "QEMU-StdVGA";
    if (hex_id == "0x15ad") return "VMware-SVGA";
    if (hex_id == "0x102b") return "Matrox-BMC";
    if (hex_id == "0x1a03") return "ASPEED-BMC";
    return std::string(hex_id);
}

// ------------------------------------------------------------------------------
// 4. MULTI-MONITOR COMPOSITE KMS-DRM & THREAD-SAFE X11 FALLBACK CAPTURE
// ------------------------------------------------------------------------------
void fill_canvas_background_bgra(std::uint8_t* bgra, int w, int h) noexcept {
    const int total = w * h;
    for (int i = 0; i < total; ++i) {
        bgra[i * 4 + 0] = 0x11;
        bgra[i * 4 + 1] = 0x08;
        bgra[i * 4 + 2] = 0x05;
        bgra[i * 4 + 3] = 255U;
    }
}

void draw_rect_outline_bgra(
    std::uint8_t* bgra, int canvas_w, int canvas_h,
    int rx, int ry, int rw, int rh,
    std::uint8_t r, std::uint8_t g, std::uint8_t b) noexcept
{
    const int x0 = std::clamp(rx, 0, canvas_w - 1);
    const int y0 = std::clamp(ry, 0, canvas_h - 1);
    const int x1 = std::clamp(rx + rw - 1, 0, canvas_w - 1);
    const int y1 = std::clamp(ry + rh - 1, 0, canvas_h - 1);

    for (int x = x0; x <= x1; ++x) {
        std::uint8_t* top = bgra + (static_cast<std::size_t>(y0) * canvas_w + x) * 4U;
        std::uint8_t* bot = bgra + (static_cast<std::size_t>(y1) * canvas_w + x) * 4U;
        top[0] = b; top[1] = g; top[2] = r; top[3] = 255U;
        bot[0] = b; bot[1] = g; bot[2] = r; bot[3] = 255U;
    }
    for (int y = y0; y <= y1; ++y) {
        std::uint8_t* lft = bgra + (static_cast<std::size_t>(y) * canvas_w + x0) * 4U;
        std::uint8_t* rgt = bgra + (static_cast<std::size_t>(y) * canvas_w + x1) * 4U;
        lft[0] = b; lft[1] = g; lft[2] = r; lft[3] = 255U;
        rgt[0] = b; rgt[1] = g; rgt[2] = r; rgt[3] = 255U;
    }
}

bool capture_via_drm_fleet_locked(
    int display_index,
    int max_w,
    int max_h,
    std::uint8_t* out_bgra,
    int out_capacity,
    int* out_w,
    int* out_h)
{
    ScopedDrmFleet fleet;
    enumerate_drm_monitors_locked(fleet);
    if (fleet.monitors.empty()) return false;

    std::vector<const DiscoveredMonitor*> targets;
    if (display_index >= 1 && display_index <= static_cast<int>(fleet.monitors.size())) {
        targets.push_back(&fleet.monitors[static_cast<std::size_t>(display_index - 1)]);
    } else {
        for (const auto& m : fleet.monitors) targets.push_back(&m);
    }

    int min_x = targets[0]->logical_x;
    int min_y = targets[0]->logical_y;
    int max_x = targets[0]->logical_x + targets[0]->logical_w;
    int max_y = targets[0]->logical_y + targets[0]->logical_h;
    for (const auto* m : targets) {
        min_x = std::min(min_x, m->logical_x);
        min_y = std::min(min_y, m->logical_y);
        max_x = std::max(max_x, m->logical_x + m->logical_w);
        max_y = std::max(max_y, m->logical_y + m->logical_h);
    }

    const int virt_w = std::max(1, max_x - min_x);
    const int virt_h = std::max(1, max_y - min_y);
    const double scale = std::min({
        1.0,
        static_cast<double>(max_w) / static_cast<double>(virt_w),
        static_cast<double>(max_h) / static_cast<double>(virt_h)
    });

    const int canvas_w = std::max(16, static_cast<int>(virt_w * scale) & ~1);
    const int canvas_h = std::max(16, static_cast<int>(virt_h * scale) & ~1);
    if (canvas_w * canvas_h * 4 > out_capacity) return false;

    fill_canvas_background_bgra(out_bgra, canvas_w, canvas_h);

    int rendered_count = 0;
    for (const auto* m : targets) {
        const int dx = std::clamp(static_cast<int>(std::llround((m->logical_x - min_x) * scale)), 0, canvas_w - 8);
        const int dy = std::clamp(static_cast<int>(std::llround((m->logical_y - min_y) * scale)), 0, canvas_h - 8);
        const int dw = std::clamp(static_cast<int>(std::llround(m->logical_w * scale)), 8, canvas_w - dx);
        const int dh = std::clamp(static_cast<int>(std::llround(m->logical_h * scale)), 8, canvas_h - dy);

        bool mon_ok = detile_dmabuf_rect_into_canvas_locked(
            m->card_idx, m->card_fd, m->fb2,
            m->src_x, m->src_y, m->src_w, m->src_h,
            out_bgra, canvas_w, canvas_h,
            dx, dy, dw, dh);

        if (!mon_ok) {
            mon_ok = linear_drm_rect_into_canvas_locked(
                m->card_fd, m->fb2,
                m->src_x, m->src_y, m->src_w, m->src_h,
                out_bgra, canvas_w, canvas_h,
                dx, dy, dw, dh);
        }

        if (mon_ok) {
            ++rendered_count;
            if (targets.size() > 1U) {
                draw_rect_outline_bgra(out_bgra, canvas_w, canvas_h, dx, dy, dw, dh, 0x33, 0x41, 0x55);
            }
        }
    }

    if (rendered_count == 0) return false;

    *out_w = canvas_w;
    *out_h = canvas_h;
    g_last_diag = "KMS-DRM-COMPOSITE (" + std::to_string(rendered_count) + "/" +
                  std::to_string(fleet.monitors.size()) + " monitors, virtual=" +
                  std::to_string(virt_w) + "x" + std::to_string(virt_h) + ")";
    return true;
}

std::uint8_t extract_masked_u8(std::uint32_t px, unsigned long raw_mask) noexcept {
    const auto mask = static_cast<std::uint32_t>(raw_mask);
    if (mask == 0U) return 0U;
    const int shift = __builtin_ctz(mask);
    const int bits  = __builtin_popcount(mask);
    const std::uint32_t val = (px & mask) >> shift;
    if (bits == 8) return static_cast<std::uint8_t>(val);
    if (bits > 8)  return static_cast<std::uint8_t>(val >> (bits - 8));
    return static_cast<std::uint8_t>((val * 255U) / ((1U << bits) - 1U));
}

bool capture_via_x11_locked(
    const std::vector<LinuxSessionEntry>& sessions,
    int display_index,
    int max_w,
    int max_h,
    std::uint8_t* out_bgra,
    int out_capacity,
    int* out_w,
    int* out_h)
{
    const X11Api* x11 = get_x11_locked();
    if (!x11) return false;

    std::vector<std::string> displays;
    std::vector<std::string> xauths;
    for (const auto& s : sessions) {
        if (!s.display.empty() && s.display[0] == ':') displays.push_back(s.display);
        if (!s.xauthority.empty()) xauths.push_back(s.xauthority);
    }
    if (displays.empty() && ::access("/tmp/.X11-unix/X0", F_OK) == 0) {
        displays.emplace_back(":0");
    }

    for (const auto& disp : displays) {
        bool auth_applied = false;
        if (x11->XSetAuthorization) {
            for (const auto& xp : xauths) {
                std::string cname;
                std::vector<char> cdata;
                if (try_read_xauth_cookie(xp, cname, cdata)) {
                    x11->XSetAuthorization(
                        cname.data(), static_cast<int>(cname.size()),
                        cdata.data(), static_cast<int>(cdata.size()));
                    auth_applied = true;
                    break;
                }
            }
        }

        void* dpy = x11->XOpenDisplay(disp.c_str());
        if (auth_applied && x11->XSetAuthorization) {
            x11->XSetAuthorization(nullptr, 0, nullptr, 0);
        }
        if (!dpy) continue;

        const int scr = x11->XDefaultScreen(dpy);
        const int root_w = x11->XDisplayWidth(dpy, scr);
        const int root_h = x11->XDisplayHeight(dpy, scr);
        const unsigned long root = x11->XDefaultRootWindowSimple(dpy);

        int cap_x = 0, cap_y = 0, cap_w = root_w, cap_h = root_h;
        if (display_index >= 1 && x11->XRRGetMonitors && x11->XRRFreeMonitors) {
            int nmon = 0;
            if (CtsXRRMonitorInfo* mons = x11->XRRGetMonitors(dpy, root, 1, &nmon)) {
                if (display_index <= nmon) {
                    const auto& m = mons[display_index - 1];
                    cap_x = std::clamp(m.x, 0, std::max(0, root_w - 16));
                    cap_y = std::clamp(m.y, 0, std::max(0, root_h - 16));
                    cap_w = std::clamp(m.width, 16, root_w - cap_x);
                    cap_h = std::clamp(m.height, 16, root_h - cap_y);
                }
                x11->XRRFreeMonitors(mons);
            }
        }

        bool captured = false;
        if (cap_w > 0 && cap_h > 0) {
            CtsXImage* img = x11->XGetImage(
                dpy, root, cap_x, cap_y,
                static_cast<unsigned int>(cap_w),
                static_cast<unsigned int>(cap_h),
                ~0UL, 2);

            if (img && img->data && img->bits_per_pixel >= 16) {
                const double scale = std::min({
                    1.0,
                    static_cast<double>(max_w) / static_cast<double>(cap_w),
                    static_cast<double>(max_h) / static_cast<double>(cap_h)
                });
                const int dst_w = std::max(16, static_cast<int>(cap_w * scale) & ~1);
                const int dst_h = std::max(16, static_cast<int>(cap_h * scale) & ~1);

                if (dst_w * dst_h * 4 <= out_capacity) {
                    const int bytes_pp = img->bits_per_pixel / 8;
                    const bool use_masks = (bytes_pp >= 3 && img->red_mask != 0UL && img->blue_mask != 0UL);
                    bool any_lit_pixel = false;

                    for (int dy = 0; dy < dst_h; ++dy) {
                        const int sy = std::min(cap_h - 1, static_cast<int>((static_cast<std::int64_t>(dy) * cap_h) / dst_h));
                        const auto* src_row = reinterpret_cast<const std::uint8_t*>(img->data) +
                                              static_cast<std::size_t>(sy) * img->bytes_per_line;
                        std::uint8_t* dst_row = out_bgra + static_cast<std::size_t>(dy) * dst_w * 4U;

                        for (int dx = 0; dx < dst_w; ++dx) {
                            const int sx = std::min(cap_w - 1, static_cast<int>((static_cast<std::int64_t>(dx) * cap_w) / dst_w));
                            const std::uint8_t* p = src_row + sx * bytes_pp;

                            std::uint8_t b = 0, g = 0, r = 0;
                            if (use_masks && bytes_pp == 4) {
                                std::uint32_t px = 0;
                                std::memcpy(&px, p, 4);
                                r = extract_masked_u8(px, img->red_mask);
                                g = extract_masked_u8(px, img->green_mask);
                                b = extract_masked_u8(px, img->blue_mask);
                            } else if (bytes_pp >= 3) {
                                b = p[0]; g = p[1]; r = p[2];
                            }

                            if ((b | g | r) != 0U) any_lit_pixel = true;
                            dst_row[dx * 4 + 0] = b;
                            dst_row[dx * 4 + 1] = g;
                            dst_row[dx * 4 + 2] = r;
                            dst_row[dx * 4 + 3] = 255U;
                        }
                    }

                    if (any_lit_pixel) {
                        *out_w = dst_w;
                        *out_h = dst_h;
                        g_last_diag = "X11 (" + disp + " " + std::to_string(cap_w) + "x" + std::to_string(cap_h) + ")";
                        captured = true;
                    }
                }
                x11->XDestroyImage(img);
            }
        }

        x11->XCloseDisplay(dpy);
        if (captured) return true;
    }

    return false;
}

} // namespace

extern "C" {

int cts_get_last_capture_diag(char* out_utf8, int max_bytes) {
    if (!out_utf8 || max_bytes < 16) return -1;
    std::lock_guard<std::mutex> lk(g_shim_mtx);
    const std::size_t n = std::min(g_last_diag.size(), static_cast<std::size_t>(max_bytes - 1));
    std::memcpy(out_utf8, g_last_diag.data(), n);
    out_utf8[n] = '\0';
    return static_cast<int>(n);
}

int cts_probe_sessions_and_gpu_json(char* out_utf8, int max_bytes) {
    if (!out_utf8 || max_bytes < 256) return -1;
    std::lock_guard<std::mutex> lk(g_shim_mtx);

    const auto sessions = discover_sessions();
    ScopedDrmFleet fleet;
    enumerate_drm_monitors_locked(fleet);

    std::vector<std::string> gpu_vendors;
    bool has_render_node = false;
    if (DIR* ddir = ::opendir("/sys/class/drm")) {
        while (dirent* ent = ::readdir(ddir)) {
            const std::string name(ent->d_name);
            if (name.starts_with("renderD")) {
                has_render_node = true;
            } else if (name.starts_with("card") && name.find('-') == std::string::npos) {
                const std::string ven = read_small_file_trimmed("/sys/class/drm/" + name + "/device/vendor");
                if (!ven.empty()) {
                    const std::string mapped = map_pci_vendor(ven);
                    if (std::find(gpu_vendors.begin(), gpu_vendors.end(), mapped) == gpu_vendors.end()) {
                        gpu_vendors.push_back(mapped);
                    }
                }
            }
        }
        ::closedir(ddir);
    }

    bool has_vaapi = false;
    if (void* va = ::dlopen("libva.so.2", RTLD_LAZY | RTLD_LOCAL)) { has_vaapi = true; ::dlclose(va); }
    bool has_nvenc = false;
    if (void* nv = ::dlopen("libnvidia-encode.so.1", RTLD_LAZY | RTLD_LOCAL)) { has_nvenc = true; ::dlclose(nv); }

    const bool drm_loaded = (get_drm_locked() != nullptr);
    const bool egl_loaded = (get_egl_gles_locked() != nullptr);
    const bool x11_loaded = (!drm_loaded) && (get_x11_locked() != nullptr);
    const std::string tier = (has_render_node && (has_vaapi || has_nvenc))
        ? "tier1_hw_video"
        : "tier2_dirty_rect_zstd";

    std::ostringstream oss;
    oss << "{\"platform\":\"linux\",\"recommended_tier\":\"" << tier << "\","
        << "\"drm_available\":" << (drm_loaded ? "true" : "false") << ","
        << "\"egl_dmabuf_available\":" << (egl_loaded ? "true" : "false") << ","
        << "\"x11_available\":" << (x11_loaded ? "true" : "false") << ","
        << "\"vaapi_available\":" << (has_vaapi ? "true" : "false") << ","
        << "\"nvenc_available\":" << (has_nvenc ? "true" : "false") << ","
        << "\"last_capture_backend\":\"" << json_escape(g_last_diag) << "\","
        << "\"gpus\":[";
    for (std::size_t i = 0; i < gpu_vendors.size(); ++i) {
        if (i > 0) oss << ",";
        oss << "\"" << json_escape(gpu_vendors[i]) << "\"";
    }
    oss << "],\"monitors\":[";
    for (std::size_t i = 0; i < fleet.monitors.size(); ++i) {
        const auto& m = fleet.monitors[i];
        if (i > 0) oss << ",";
        oss << "{\"id\":" << m.id
            << ",\"name\":\"" << json_escape(m.name) << "\""
            << ",\"x\":" << m.logical_x
            << ",\"y\":" << m.logical_y
            << ",\"width\":" << m.logical_w
            << ",\"height\":" << m.logical_h
            << ",\"primary\":" << (m.primary ? "true" : "false") << "}";
    }
    oss << "],\"sessions\":[";
    for (std::size_t i = 0; i < sessions.size(); ++i) {
        const auto& s = sessions[i];
        if (i > 0) oss << ",";
        oss << "{\"session_id\":\"" << json_escape(s.id) << "\","
            << "\"user\":\"" << json_escape(s.user) << "\","
            << "\"uid\":" << s.uid << ","
            << "\"seat\":\"" << json_escape(s.seat) << "\","
            << "\"type\":\"" << json_escape(s.type) << "\","
            << "\"class\":\"" << json_escape(s.session_class) << "\","
            << "\"display\":\"" << json_escape(s.display) << "\","
            << "\"active\":" << (s.active ? "true" : "false") << "}";
    }
    oss << "]}";

    const std::string json = oss.str();
    if (static_cast<int>(json.size()) + 1 > max_bytes) return -2;
    std::memcpy(out_utf8, json.data(), json.size() + 1U);
    return static_cast<int>(json.size());
}

int cts_capture_display_bgra_ex(
    int display_index,
    int max_width,
    int max_height,
    std::uint8_t* out_bgra,
    int out_capacity,
    int* out_width,
    int* out_height)
{
    if (!out_bgra || !out_width || !out_height ||
        max_width < 64 || max_height < 64 || out_capacity < 64 * 64 * 4) {
        return -1;
    }

    std::lock_guard<std::mutex> lk(g_shim_mtx);
    const int clamped_w = std::min(max_width, 1920);
    const int clamped_h = std::min(max_height, 1080);

    if (capture_via_drm_fleet_locked(display_index, clamped_w, clamped_h, out_bgra, out_capacity, out_width, out_height)) {
        return 1;
    }

    const auto sessions = discover_sessions();
    if (capture_via_x11_locked(sessions, display_index, clamped_w, clamped_h, out_bgra, out_capacity, out_width, out_height)) {
        return 2;
    }

    g_last_diag = std::string("FALLBACK (drm=") + (get_drm_locked() ? "yes" : "no") +
                  ", egl=" + (get_egl_gles_locked() ? "yes" : "no") + ")";
    return 0;
}

int cts_capture_display_bgra(
    int max_width,
    int max_height,
    std::uint8_t* out_bgra,
    int out_capacity,
    int* out_width,
    int* out_height)
{
    return cts_capture_display_bgra_ex(0, max_width, max_height, out_bgra, out_capacity, out_width, out_height);
}

int cts_pty_open(int cols, int rows, int* out_pid) {
    if (!out_pid) return -1;
    *out_pid = -1;

    winsize ws{};
    ws.ws_col = static_cast<unsigned short>(std::clamp(cols, 40, 300));
    ws.ws_row = static_cast<unsigned short>(std::clamp(rows, 10, 120));

    int master_fd = -1;
    int slave_fd  = -1;
    if (::openpty(&master_fd, &slave_fd, nullptr, nullptr, &ws) != 0) {
        return -1;
    }

    const char* shell_bin = "/bin/bash";
    if (::access(shell_bin, X_OK) != 0) {
        shell_bin = "/bin/sh";
    }

    // Prepare execve arguments & environment before fork() so child runs strictly async-signal-safe syscalls
    char arg0[] = "-bash";
    char arg0_sh[] = "-sh";
    char* const child_argv_bash[] = {arg0, nullptr};
    char* const child_argv_sh[]   = {arg0_sh, nullptr};
    char* const* chosen_argv = (std::strcmp(shell_bin, "/bin/bash") == 0) ? child_argv_bash : child_argv_sh;

    char env_term[] = "TERM=xterm-256color";
    char env_path[] = "PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    char env_home[] = "HOME=/root";
    char env_lang[] = "LANG=C.UTF-8";
    char* const child_env[] = {env_term, env_path, env_home, env_lang, nullptr};

    const pid_t pid = ::fork();
    if (pid < 0) {
        (void)::close(master_fd);
        (void)::close(slave_fd);
        return -1;
    }

    if (pid == 0) {
        (void)::close(master_fd);
        (void)::setsid();
        (void)::ioctl(slave_fd, TIOCSCTTY, 0);

        (void)::dup2(slave_fd, STDIN_FILENO);
        (void)::dup2(slave_fd, STDOUT_FILENO);
        (void)::dup2(slave_fd, STDERR_FILENO);
        if (slave_fd > STDERR_FILENO) {
            (void)::close(slave_fd);
        }

        for (int fd = 3; fd < 1024; ++fd) {
            (void)::close(fd);
        }

        ::signal(SIGINT, SIG_DFL);
        ::signal(SIGQUIT, SIG_DFL);
        ::signal(SIGTERM, SIG_DFL);
        ::signal(SIGHUP, SIG_DFL);
        ::signal(SIGPIPE, SIG_DFL);

        ::execve(shell_bin, chosen_argv, child_env);
        ::_exit(127);
    }

    (void)::close(slave_fd);
    const int fd_flags = ::fcntl(master_fd, F_GETFD, 0);
    if (fd_flags != -1) (void)::fcntl(master_fd, F_SETFD, fd_flags | FD_CLOEXEC);
    const int fl_flags = ::fcntl(master_fd, F_GETFL, 0);
    if (fl_flags != -1) (void)::fcntl(master_fd, F_SETFL, fl_flags | O_NONBLOCK);

    *out_pid = static_cast<int>(pid);
    return master_fd;
}

int cts_pty_read(
    int master_fd,
    int pid,
    std::uint8_t* out_buf,
    int max_len,
    int* out_exited,
    int* out_exit_code)
{
    if (master_fd < 0 || !out_buf || max_len <= 0 || !out_exited || !out_exit_code) {
        return -1;
    }

    *out_exited = 0;
    *out_exit_code = 0;

    ssize_t n = ::read(master_fd, out_buf, static_cast<std::size_t>(max_len));
    if (n < 0) {
        if (errno == EAGAIN || errno == EWOULDBLOCK || errno == EINTR || errno == EIO) {
            n = 0;
        } else {
            n = 0;
        }
    }

    if (pid > 0) {
        int status = 0;
        const pid_t w = ::waitpid(static_cast<pid_t>(pid), &status, WNOHANG);
        if (w == static_cast<pid_t>(pid)) {
            *out_exited = 1;
            if (WIFEXITED(status)) {
                *out_exit_code = WEXITSTATUS(status);
            } else if (WIFSIGNALED(status)) {
                *out_exit_code = 128 + WTERMSIG(status);
            }
        } else if (w == -1 && errno == ECHILD) {
            *out_exited = 1;
        }
    }

    return static_cast<int>(n);
}

int cts_pty_write(int master_fd, const std::uint8_t* data, int len) {
    if (master_fd < 0 || !data || len <= 0) return 0;

    int written = 0;
    while (written < len) {
        pollfd pfd{master_fd, POLLOUT, 0};
        const int prc = ::poll(&pfd, 1, 400);
        if (prc <= 0) break;

        const ssize_t wn = ::write(master_fd, data + written, static_cast<std::size_t>(len - written));
        if (wn < 0) {
            if (errno == EINTR) continue;
            break;
        }
        written += static_cast<int>(wn);
    }
    return written;
}

int cts_pty_resize(int master_fd, int cols, int rows) {
    if (master_fd < 0) return -1;
    winsize ws{};
    ws.ws_col = static_cast<unsigned short>(std::clamp(cols, 40, 300));
    ws.ws_row = static_cast<unsigned short>(std::clamp(rows, 10, 120));
    return ::ioctl(master_fd, TIOCSWINSZ, &ws);
}

void cts_pty_close(int master_fd, int pid) {
    if (master_fd >= 0) {
        (void)::close(master_fd);
    }
    if (pid > 0) {
        (void)::kill(-static_cast<pid_t>(pid), SIGHUP);
        (void)::kill(static_cast<pid_t>(pid), SIGTERM);
        int status = 0;
        for (int attempt = 0; attempt < 10; ++attempt) {
            const pid_t w = ::waitpid(static_cast<pid_t>(pid), &status, WNOHANG);
            if (w == static_cast<pid_t>(pid) || (w == -1 && errno == ECHILD)) {
                return;
            }
            ::usleep(15000);
        }
        (void)::kill(static_cast<pid_t>(pid), SIGKILL);
        (void)::waitpid(static_cast<pid_t>(pid), &status, WNOHANG);
    }
}

} // extern "C"