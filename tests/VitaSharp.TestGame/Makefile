# VitaSharp test game: builds build/VitaSharpTest.vpk with VitaSDK (no CMake needed).
# Needs VITASDK set (or VitaSDK in ~/vitasdk) and its bin folder on PATH.

TITLE_ID    := VSTEST001
TITLE_NAME  := VitaSharp Test
APP_VERSION := 01.00
TARGET      := VitaSharpTest

VITASDK     ?= $(HOME)/vitasdk
PREFIX      := $(VITASDK)/bin/arm-vita-eabi
CC          := $(PREFIX)-gcc
STRIP       := $(PREFIX)-strip

BUILD_DIR   := build
SRC_DIR     := src
SHADER_DIR  := third_party/vita2d-shaders

SOURCES_C   := $(wildcard $(SRC_DIR)/*.c)
SOURCES_S   := $(wildcard $(SRC_DIR)/*.S)
OBJECTS     := $(patsubst $(SRC_DIR)/%.c,$(BUILD_DIR)/%.o,$(SOURCES_C)) \
               $(patsubst $(SRC_DIR)/%.S,$(BUILD_DIR)/%.o,$(SOURCES_S))

CFLAGS      := -O2 -g -std=gnu11 -Wall -Wextra -Wno-unused-parameter -ffast-math -mfloat-abi=hard
ASFLAGS     := -Wa,-I$(SHADER_DIR)
# headroom after the code segment for the SCE module tables vita-elf-create appends there (the default linker
# script reserves __sce_headroom bytes; the import tables of the plugin libraries made them pass 4 KB)
LDFLAGS     := -Wl,-q -Wl,--defsym,__sce_headroom=0x2000

# stubs of firmware libraries VitaSDK has none for (stubs/firmware_stubs.yml)
STUBS_DIR   := $(BUILD_DIR)/stubs
STUBS_DONE  := $(STUBS_DIR)/.built

# ------------------------------------------------------------------ the test game's plugins (README.md, "Plugins")
# testkmod.skprx (kernel module), testkorder / testkfail / testknores / testkorphan.skprx (testkaux.c, one build per
# kind), testumod / testumod_all / testumod_other.suprx (user plugins, testumod.c), testkcorrupt.skprx (no module).
PLUGIN_SRC        := plugins
PLUGIN_BUILD      := $(BUILD_DIR)/plugins
PLUGIN_STUBS_DIR  := $(BUILD_DIR)/plugin_stubs
PLUGIN_STUBS_DONE := $(PLUGIN_STUBS_DIR)/.built
KMOD_STUBS_DIR    := $(BUILD_DIR)/kmod_stubs
KMOD_STUBS_DONE   := $(KMOD_STUBS_DIR)/.built
UMOD_STUBS_DIR    := $(BUILD_DIR)/umod_stubs
UMOD_STUBS_DONE   := $(UMOD_STUBS_DIR)/.built
PLUGIN_HEADERS    := $(PLUGIN_SRC)/vstest_plugins.h $(PLUGIN_SRC)/plugin_framework.h

PLUGIN_CFLAGS     := -O2 -std=gnu11 -Wall -Wextra -Wno-unused-parameter -nostdlib -nostartfiles \
	-fno-tree-loop-distribute-patterns -I$(PLUGIN_SRC)
PLUGIN_LDFLAGS    := -Wl,-q -nostdlib -nostartfiles
KERNEL_LIBS       := -L$(PLUGIN_STUBS_DIR) -lPluginFrameworkForKernel_stub \
	-lSceSysclibForDriver_stub -lSceSysmemForDriver_stub -lSceThreadmgrForDriver_stub -lSceCpuForDriver_stub \
	-lSceCpuForKernel_stub -lSceDebugForDriver_stub \
	-lSceSysrootForKernel_stub -lSceSysrootForDriver_stub -lSceModulemgrForKernel_stub_weak -lgcc
USER_PLUGIN_LIBS  := -L$(PLUGIN_STUBS_DIR) -lPluginFramework_stub -L$(KMOD_STUBS_DIR) -lVsTestKmod_stub_weak \
	-lSceLibKernel_stub -lSceKernelThreadMgr_stub -lgcc

KERNEL_AUX        := testkorder testkfail testknores testkorphan
USER_PLUGINS      := testumod testumod_all testumod_other
PLUGIN_FILES      := $(PLUGIN_BUILD)/testkmod.skprx $(patsubst %,$(PLUGIN_BUILD)/%.skprx,$(KERNEL_AUX)) \
	$(patsubst %,$(PLUGIN_BUILD)/%.suprx,$(USER_PLUGINS)) $(PLUGIN_BUILD)/testkcorrupt.skprx
PLUGIN_VPK_ITEMS  := $(foreach f,$(PLUGIN_FILES),-a $(f)=plugins/$(notdir $(f)))

# the kind each module of testkaux.c / testumod.c is built as
kind_testkorder      := VSTK_ID_ORDER
kind_testkfail       := VSTK_ID_FAIL
kind_testknores      := VSTK_ID_NORES
kind_testkorphan     := VSTK_ID_ORPHAN
kind_testumod        := VSTK_ID_UMOD
kind_testumod_all    := VSTK_ID_UMOD_ALL
kind_testumod_other  := VSTK_ID_UMOD_OTHER

LIBS := \
	-lSceGxm_stub -lSceDisplay_stub -lSceCtrl_stub -lSceTouch_stub -lSceMotion_stub -lSceSystemGesture_stub -lSceCamera_stub \
	-lSceAudio_stub -lSceNgsUser_stub -lSceAvPlayer_stub -lSceVideodec_stub -lSceCommonDialog_stub -lSceAppUtil_stub -lSceAppMgr_stub -lSceSysmodule_stub -lSceRegistryMgr_stub -lSceAVConfig_stub -lSceUdcd_stub -lScePvf_stub \
	-lScePower_stub -lSceRtc_stub -lSceNetCtl_stub -lSceNet_stub -lScePspnetAdhoc_stub -lSceNpTrophy_stub -lSceNpBasic_stub -lSceNearUtil_stub -lSceNpCommerce2_stub -lSceNpMessage_stub -lSceLibKernel_stub \
	-lSceKernelThreadMgr_stub -lSceIofilemgr_stub -lSceSysmem_stub -lSceProcessmgr_stub -lSceKernelModulemgr_stub \
	-L$(STUBS_DIR) -lSceMgVideo_stub -lSceMarlinHci_stub -lSceKernelForMono_stub -lSceLibG729_stub -lSceNetInternal_stub \
	-L$(KMOD_STUBS_DIR) -lVsTestKmod_stub_weak \
	-L$(UMOD_STUBS_DIR) -lVsTestUmod_stub_weak -lVsTestUmodAll_stub_weak -lVsTestUmodOther_stub_weak \
	-lSceNpManager_stub -lm

.PHONY: all clean

all: $(BUILD_DIR)/$(TARGET).vpk

$(BUILD_DIR):
	mkdir -p $(BUILD_DIR)/sce_sys

$(BUILD_DIR)/%.o: $(SRC_DIR)/%.c $(wildcard $(SRC_DIR)/*.h) $(PLUGIN_HEADERS) | $(BUILD_DIR)
	$(CC) $(CFLAGS) -I$(PLUGIN_SRC) -c $< -o $@

$(BUILD_DIR)/%.o: $(SRC_DIR)/%.S $(wildcard $(SHADER_DIR)/*.gxp) | $(BUILD_DIR)
	$(CC) $(ASFLAGS) -c $< -o $@

$(STUBS_DONE): stubs/firmware_stubs.yml | $(BUILD_DIR)
	rm -rf $(STUBS_DIR)
	mkdir -p $(STUBS_DIR)
	vita-libs-gen $< $(STUBS_DIR)
	$(MAKE) -C $(STUBS_DIR)
	touch $@

$(PLUGIN_BUILD): | $(BUILD_DIR)
	mkdir -p $(PLUGIN_BUILD)

$(PLUGIN_STUBS_DONE): $(PLUGIN_SRC)/plugin_stubs.yml | $(BUILD_DIR)
	rm -rf $(PLUGIN_STUBS_DIR)
	mkdir -p $(PLUGIN_STUBS_DIR)
	vita-libs-gen $< $(PLUGIN_STUBS_DIR)
	$(MAKE) -C $(PLUGIN_STUBS_DIR)
	touch $@

$(PLUGIN_BUILD)/testkmod.elf: $(PLUGIN_SRC)/testkmod.c $(PLUGIN_HEADERS) $(PLUGIN_STUBS_DONE) | $(PLUGIN_BUILD)
	$(CC) $(PLUGIN_CFLAGS) $(PLUGIN_LDFLAGS) $< $(KERNEL_LIBS) -o $@

# the stubs of testkmod's libraries (the app and the other plugins import them)
$(KMOD_STUBS_DONE): $(PLUGIN_BUILD)/testkmod.elf $(PLUGIN_SRC)/testkmod.yml
	rm -rf $(KMOD_STUBS_DIR)
	mkdir -p $(KMOD_STUBS_DIR)
	vita-elf-export k $< $(PLUGIN_SRC)/testkmod.yml $(KMOD_STUBS_DIR)/testkmod.db.yml
	vita-libs-gen $(KMOD_STUBS_DIR)/testkmod.db.yml $(KMOD_STUBS_DIR)
	$(MAKE) -C $(KMOD_STUBS_DIR)
	touch $@

$(PLUGIN_BUILD)/testk%.elf: $(PLUGIN_SRC)/testkaux.c $(PLUGIN_HEADERS) $(PLUGIN_STUBS_DONE) $(KMOD_STUBS_DONE) | $(PLUGIN_BUILD)
	$(CC) $(PLUGIN_CFLAGS) -DVSTK_KIND=$(kind_testk$*) $(PLUGIN_LDFLAGS) $< \
		-L$(KMOD_STUBS_DIR) -lVsTestKmodForKernel_stub -lVsTestNobodyForKernel_stub $(KERNEL_LIBS) -o $@

$(PLUGIN_BUILD)/testu%.elf: $(PLUGIN_SRC)/testumod.c $(PLUGIN_HEADERS) $(PLUGIN_STUBS_DONE) $(KMOD_STUBS_DONE) | $(PLUGIN_BUILD)
	$(CC) $(PLUGIN_CFLAGS) -DVSUM_KIND=$(kind_testu$*) $(PLUGIN_LDFLAGS) $< $(USER_PLUGIN_LIBS) -o $@

$(PLUGIN_BUILD)/%.velf: $(PLUGIN_BUILD)/%.elf $(PLUGIN_SRC)/%.yml
	vita-elf-create -e $(PLUGIN_SRC)/$*.yml $< $@

$(PLUGIN_BUILD)/%.skprx: $(PLUGIN_BUILD)/%.velf
	vita-make-fself $< $@

$(PLUGIN_BUILD)/%.suprx: $(PLUGIN_BUILD)/%.velf
	vita-make-fself $< $@

# a file the configuration names that is no module at all
$(PLUGIN_BUILD)/testkcorrupt.skprx: | $(PLUGIN_BUILD)
	echo "VitaSharp test game: this file is not a module" > $@

# the stubs of the user plugins' libraries (the app imports them weak: it starts without them)
$(UMOD_STUBS_DONE): $(patsubst %,$(PLUGIN_BUILD)/%.elf,$(USER_PLUGINS)) $(patsubst %,$(PLUGIN_SRC)/%.yml,$(USER_PLUGINS))
	rm -rf $(UMOD_STUBS_DIR)
	mkdir -p $(UMOD_STUBS_DIR)
	for plugin in $(USER_PLUGINS); do \
		vita-elf-export u $(PLUGIN_BUILD)/$$plugin.elf $(PLUGIN_SRC)/$$plugin.yml $(UMOD_STUBS_DIR)/$$plugin.db.yml || exit 1; \
		mkdir -p $(UMOD_STUBS_DIR)/$$plugin || exit 1; \
		vita-libs-gen $(UMOD_STUBS_DIR)/$$plugin.db.yml $(UMOD_STUBS_DIR)/$$plugin || exit 1; \
		$(MAKE) -C $(UMOD_STUBS_DIR)/$$plugin || exit 1; \
		cp $(UMOD_STUBS_DIR)/$$plugin/*.a $(UMOD_STUBS_DIR)/ || exit 1; \
	done
	touch $@

$(BUILD_DIR)/$(TARGET).elf: $(OBJECTS) $(STUBS_DONE) $(KMOD_STUBS_DONE) $(UMOD_STUBS_DONE)
	$(CC) $(CFLAGS) $(LDFLAGS) $(OBJECTS) $(LIBS) -o $@

$(BUILD_DIR)/$(TARGET).velf: $(BUILD_DIR)/$(TARGET).elf
	vita-elf-create $< $@

$(BUILD_DIR)/eboot.bin: $(BUILD_DIR)/$(TARGET).velf
	vita-make-fself -s $< $@

$(BUILD_DIR)/sce_sys/param.sfo: Makefile | $(BUILD_DIR)
	vita-mksfoex -s APP_VER=$(APP_VERSION) -s TITLE_ID=$(TITLE_ID) "$(TITLE_NAME)" $@

$(BUILD_DIR)/sce_sys/icon0.png: assets/icon0.png | $(BUILD_DIR)
	cp $< $@

$(BUILD_DIR)/$(TARGET).vpk: $(BUILD_DIR)/eboot.bin $(BUILD_DIR)/sce_sys/param.sfo $(BUILD_DIR)/sce_sys/icon0.png assets/vstest.mp4 \
		$(PLUGIN_FILES)
	vita-pack-vpk -s $(BUILD_DIR)/sce_sys/param.sfo -b $(BUILD_DIR)/eboot.bin \
		-a $(BUILD_DIR)/sce_sys/icon0.png=sce_sys/icon0.png -a assets/vstest.mp4=movie/vstest.mp4 $(PLUGIN_VPK_ITEMS) $@

clean:
	rm -rf $(BUILD_DIR)
