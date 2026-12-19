OUT := $(CURDIR)/bin/arcsec
PKGS := libportal gstreamer-app-1.0
.PHONY: all
all:
	dotnet publish Arcsec.Linux.csproj -c Release --self-contained false -o "$(OUT)"
	$(CC) -std=c11 -O2 -Wall $(CFLAGS) -o "$(OUT)/arcsec-capture" capture.c $$(pkg-config --cflags --libs $(PKGS)) $(LDFLAGS)
	$(CC) -std=c11 -O2 -Wall $(CFLAGS) -o "$(OUT)/arcsec-display" display.c $$(pkg-config --cflags --libs gstreamer-app-1.0) $(LDFLAGS)
