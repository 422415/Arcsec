package org.arcsec.viewer;
import android.os.Bundle;

oneway interface IProgress {
    void size(int width, int height, String description);
    void counters(String text);
    void finished(in Bundle report);
}
