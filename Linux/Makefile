OUT := $(CURDIR)/bin/lan-share
PKGS := libportal gstreamer-app-1.0
.PHONY: all
all:
	dotnet publish LanShare.Linux.csproj -c Release --self-contained false -o "$(OUT)"
	$(CC) -std=c11 -O2 -Wall $(CFLAGS) -o "$(OUT)/lanshare-capture" capture.c $$(pkg-config --cflags --libs $(PKGS)) $(LDFLAGS)
	$(CC) -std=c11 -O2 -Wall $(CFLAGS) -o "$(OUT)/lanshare-display" display.c $$(pkg-config --cflags --libs gstreamer-app-1.0) $(LDFLAGS)
