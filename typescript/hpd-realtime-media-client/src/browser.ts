// Hand-written runtime: what depends on the browser, decided by what it reports and never by its name. The generator copies this file unchanged.

/** The size of the picture a sender takes in, or null while nobody can say. */
export interface PictureSize {
  width: number;
  height: number;
}

/**
 * Reads the size of the frames a sender is given. A browser that reports a `media-source` says it of the frames as they
 * arrive, so it follows a shared window that is resized; one that reports none, or no size in it, is asked for the
 * track's settings.
 */
export async function sourceSize(sender: RTCRtpSender): Promise<PictureSize | null> {
  let reported: PictureSize | null = null;
  try {
    const reports = await sender.getStats();
    reports.forEach((report: { type: string; width?: unknown; height?: unknown }) => {
      if (report.type === 'media-source' && typeof report.width === 'number' && typeof report.height === 'number'
        && report.width > 0 && report.height > 0) {
        reported = { width: report.width, height: report.height };
      }
    });
  } catch {
    // The settings below still say.
  }
  if (reported) {
    return reported;
  }
  const settings = sender.track?.getSettings?.();
  return settings?.width && settings.height ? { width: settings.width, height: settings.height } : null;
}
