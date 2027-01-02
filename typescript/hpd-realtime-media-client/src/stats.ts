// Hand-written runtime: call statistics by section, as totals that never go back. The generator copies this file unchanged.
import type { MediaKind, RealtimeAudioStats, RealtimeCallStats, RealtimeVideoStats } from './types.js';

type Report = Record<string, unknown> & { id: string; type: string; timestamp?: number };
type Counters = Record<string, number>;

/** One section's sender and receiver. */
export interface StatsSection {
  kind: MediaKind;
  transceiver: RTCRtpTransceiver;
}

interface Series {
  counters: Counters;
  base: Counters;
}

/**
 * The browser restarts a counter when it makes a new stream (a new peer connection, a recycled section, a sender
 * turned off and on), so each report is followed on its own and the totals are sums over every report ever seen.
 */
export class CallStats {
  private readonly series = new Map<string, Series>();
  private readonly rates = new Map<string, { bytes: number; timestamp: number; rate?: number }>();
  private reading: Promise<unknown> = Promise.resolve();

  /** Reads the sections; reads are serialized, so an older one never lands after a newer one. */
  read(generation: number, sections: StatsSection[]): Promise<RealtimeCallStats> {
    const result = this.reading.then(() => this.collect(generation, sections));
    this.reading = result.catch(() => undefined);
    return result;
  }

  private async collect(generation: number, sections: StatsSection[]): Promise<RealtimeCallStats> {
    const result: RealtimeCallStats = {
      audio: emptyAudio(),
      video: emptyVideo(),
      screen: emptyVideo(),
      screenAudio: emptyAudio(),
      reconnects: [],
    };
    let pairRoundTrip: number | undefined;
    let remoteRoundTrip: number | undefined;

    for (const { kind, transceiver } of sections) {
      const inbound = await transceiver.receiver.getStats();
      const outbound = await transceiver.sender.getStats();
      for (const reports of [inbound, outbound] as unknown as Map<string, Report>[]) {
        reports.forEach(report => {
          if (report.type === 'candidate-pair' && report['state'] === 'succeeded' && report['nominated'] !== false) {
            pairRoundTrip = number(report['currentRoundTripTime']) ?? pairRoundTrip;
          }
        });
      }

      (inbound as unknown as Map<string, Report>).forEach(report => {
        if (report.type !== 'inbound-rtp') {
          return;
        }
        const key = `${generation}:${kind}:${report.id}`;
        const codec = codecOf(inbound as unknown as Map<string, Report>, report);
        if (kind === 'audio' || kind === 'screenAudio') {
          this.follow(key, report, 'packetsReceived', {
            receivedPackets: 'packetsReceived', lostPackets: 'packetsLost', droppedPackets: 'packetsDiscarded',
          });
          result[kind].jitter = number(report['jitter']) ?? result[kind].jitter;
          result[kind].codec = codec ?? result[kind].codec;
        } else {
          this.follow(key, report, 'packetsReceived', {
            frames: 'framesDecoded', droppedFrames: 'framesDropped', keyFrames: 'keyFramesDecoded',
            freezes: 'freezeCount', totalFreezesDuration: 'totalFreezesDuration',
          });
          const video = result[kind].inbound;
          video.width = number(report['frameWidth']);
          video.height = number(report['frameHeight']);
          video.frameRate = number(report['framesPerSecond']);
          video.bitrate = this.rate(key, report, 'bytesReceived');
          video.codec = codec;
        }
      });

      (outbound as unknown as Map<string, Report>).forEach(report => {
        const key = `${generation}:${kind}:${report.id}`;
        if (report.type === 'remote-inbound-rtp') {
          // The voice's report is preferred: it is on every call that sends audio.
          remoteRoundTrip = kind === 'audio' || remoteRoundTrip === undefined ? number(report['roundTripTime']) ?? remoteRoundTrip : remoteRoundTrip;
        } else if (report.type === 'media-source' && kind !== 'audio' && kind !== 'screenAudio') {
          this.follow(key, report, 'frames', { sourceFrames: 'frames' });
          const source = result[kind].outbound.source;
          source.width = number(report['width']);
          source.height = number(report['height']);
          source.frameRate = number(report['framesPerSecond']);
        } else if (report.type === 'outbound-rtp') {
          const codec = codecOf(outbound as unknown as Map<string, Report>, report);
          if (kind === 'audio' || kind === 'screenAudio') {
            this.follow(key, report, 'packetsSent', { sentPackets: 'packetsSent' });
            result[kind].codec ??= codec;
          } else {
            this.follow(key, report, 'packetsSent', { sentFrames: 'framesEncoded', sentKeyFrames: 'keyFramesEncoded' });
            const encoding = result[kind].outbound.encodings[0]!;
            const rid = report['rid'];
            const mode = report['scalabilityMode'];
            const limitation = report['qualityLimitationReason'];
            if (typeof rid === 'string') encoding.rid = rid;
            if (typeof mode === 'string') encoding.scalabilityMode = mode;
            if (typeof limitation === 'string') encoding.limitation = limitation;
            encoding.ssrc = number(report['ssrc']);
            // The browser keeps the report of a stream it stopped; only a sending direction is active.
            encoding.active = report['active'] !== false && sends(transceiver.currentDirection);
            encoding.codec = codec;
            encoding.width = number(report['frameWidth']);
            encoding.height = number(report['frameHeight']);
            encoding.bitrate = this.rate(key, report, 'bytesSent');
          }
        }
      });
    }

    result.roundTripTime = remoteRoundTrip ?? pairRoundTrip;
    this.addTotals(result);
    return result;
  }

  private follow(key: string, report: Report, primary: string, fields: Record<string, string>): void {
    let series = this.series.get(key);
    if (!series) {
      this.series.set(key, series = { counters: {}, base: {} });
    }
    const main = number(report[primary]);
    // The stream under this id started again: what it had counted is kept.
    if (main !== undefined && main < (series.counters['primary'] ?? 0)) {
      for (const [name, value] of Object.entries(series.counters)) {
        series.base[name] = (series.base[name] ?? 0) + value;
      }
      series.counters = {};
    }
    const values: [string, number | undefined][] = [['primary', main], ...Object.entries(fields).map(([name, field]): [string, number | undefined] => [name, number(report[field])])];
    for (const [name, value] of values) {
      // RTP's loss count may fall when a late duplicate arrives; a total here does not.
      if (value !== undefined) {
        series.counters[name] = Math.max(series.counters[name] ?? 0, value);
      }
    }
  }

  private addTotals(result: RealtimeCallStats): void {
    for (const [key, series] of this.series) {
      const kind = key.split(':')[1] as MediaKind;
      for (const name of new Set([...Object.keys(series.base), ...Object.keys(series.counters)])) {
        const value = (series.base[name] ?? 0) + (series.counters[name] ?? 0);
        if (name === 'primary') {
          continue;
        }
        if (kind === 'audio' || kind === 'screenAudio') {
          result[kind][name as 'receivedPackets' | 'lostPackets' | 'droppedPackets' | 'sentPackets'] += value;
        } else if (name === 'sourceFrames') {
          result[kind].outbound.source.frames += value;
        } else if (name === 'sentFrames') {
          result[kind].outbound.encodings[0]!.frames += value;
        } else if (name === 'sentKeyFrames') {
          result[kind].outbound.encodings[0]!.keyFrames += value;
        } else {
          result[kind].inbound[name as 'frames' | 'droppedFrames' | 'keyFrames' | 'freezes' | 'totalFreezesDuration'] += value;
        }
      }
    }
  }

  private rate(key: string, report: Report, field: string): number | undefined {
    const bytes = number(report[field]);
    const timestamp = report.timestamp;
    if (bytes === undefined || timestamp === undefined) {
      return undefined;
    }
    const previous = this.rates.get(key);
    // Browsers cache statistics briefly: without a new sample, the last rate stands.
    if (previous && timestamp === previous.timestamp) {
      return previous.rate;
    }
    const rate = previous && timestamp > previous.timestamp && bytes >= previous.bytes
      ? ((bytes - previous.bytes) * 8000) / (timestamp - previous.timestamp)
      : undefined;
    this.rates.set(key, rate === undefined ? { bytes, timestamp } : { bytes, timestamp, rate });
    return rate;
  }
}

function emptyAudio(): RealtimeAudioStats {
  return { receivedPackets: 0, lostPackets: 0, droppedPackets: 0, sentPackets: 0 };
}

function emptyVideo(): RealtimeVideoStats {
  return {
    inbound: { frames: 0, droppedFrames: 0, keyFrames: 0, freezes: 0, totalFreezesDuration: 0 },
    outbound: { source: { frames: 0 }, encodings: [{ active: false, frames: 0, keyFrames: 0 }] },
  };
}

function sends(direction: RTCRtpTransceiverDirection | null): boolean {
  return direction === 'sendrecv' || direction === 'sendonly';
}

function number(value: unknown): number | undefined {
  return typeof value === 'number' ? value : undefined;
}

function codecOf(reports: Map<string, Report>, report: Report): string | undefined {
  const codec = typeof report['codecId'] === 'string' ? reports.get(report['codecId']) : undefined;
  return typeof codec?.['mimeType'] === 'string' ? codec['mimeType'] : undefined;
}
