/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

import java.io.File;
import net.minecraftforge.srgutils.IMappingFile;

// Rebuild the embedded class with javac --release 8 -g:none -cp srgutils.jar BlockHelmMojangMappings.java.
public final class BlockHelmMojangMappings {
    public static void main(String[] args) throws Exception {
        IMappingFile mappings = IMappingFile.load(new File(args[0]));
        mappings.write(new File(args[1]).toPath(), IMappingFile.Format.TSRG, false);
    }
}
