// Hand-written runtime: candidates found after the offer was read. The generator copies this file unchanged.
import type { WebRtcCandidate } from './generated/models.js';

/**
 * Holds the candidates of one ICE generation until the offer that carries it is answered, then sends them in order.
 * Candidates found before the offer SDP was read are already in it and are not held.
 */
export class CandidateTrickler {
  private pending: WebRtcCandidate[] = [];
  private collecting = false;
  private ready = false;
  private flushing: Promise<void> = Promise.resolve();

  /** `send` posts the candidates, or drops them when there is no call to send them to. */
  constructor(private readonly send: (candidates: WebRtcCandidate[]) => Promise<void>) {}

  /** A new connection or ICE restart: what was held belongs to the old generation. */
  reset(): void {
    this.pending = [];
    this.collecting = false;
    this.ready = false;
  }

  /** The offer SDP has been read: what comes now is not in it. */
  offerRead(): void {
    this.collecting = true;
  }

  add(candidate: RTCIceCandidate | null): void {
    if (!this.collecting) {
      return;
    }
    this.pending.push(
      candidate
        ? { candidate: candidate.candidate, sdp_mid: candidate.sdpMid ?? null, sdp_mline_index: candidate.sdpMLineIndex ?? null }
        : { candidate: '', sdp_mid: null, sdp_mline_index: null },
    );
    if (this.ready) {
      void this.flush();
    }
  }

  /** The answer is applied and the call id known. */
  answered(): Promise<void> {
    this.ready = true;
    return this.flush();
  }

  private flush(): Promise<void> {
    this.flushing = this.flushing.then(async () => {
      if (this.pending.length === 0) {
        return;
      }
      const candidates = this.pending;
      this.pending = [];
      await this.send(candidates);
    });
    return this.flushing;
  }
}
