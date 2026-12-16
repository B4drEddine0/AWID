import { useRef, useState } from "react";
import video from "./media/awid-showcase.mp4";
import poster from "./media/awid-showcase-poster.webp";

// The hero's film: what Tunnel and Deploy do, in three minutes. Nothing of it is downloaded until the visitor presses play
// (preload="none": only the poster loads with the page), and it never starts by itself, because it has narration.
// Its captions are part of the picture. Until it starts, one button covers the poster; after that the browser's own controls take over.

export function HeroVideo() {
  const ref = useRef<HTMLVideoElement>(null);
  const [started, setStarted] = useState(false);

  const start = () => {
    setStarted(true);
    const el = ref.current;
    if (!el) return;
    el.focus();   // the button is about to go: keep the keyboard on the player
    // Refused playback (a browser setting) leaves the visitor with the browser's controls, which work.
    el.play()?.catch(() => undefined);
  };

  return (
    <div className="hv">
      <video
        ref={ref}
        className="hv-video"
        src={video}
        poster={poster}
        width={1920}
        height={1080}
        preload="none"
        playsInline
        controls={started}
        tabIndex={started ? 0 : -1}
        aria-label="AWID in three minutes: sharing a local app with Tunnel, then running it with Deploy"
      />
      {!started && (
        <button type="button" className="hv-play" onClick={start} aria-label="Play the AWID video, 3 minutes, with sound">
          <span className="hv-bar">
            <span className="hv-disc"><svg viewBox="0 0 24 24" aria-hidden="true" focusable="false"><path d="M8 5.2v13.6L19 12z" fill="currentColor" /></svg></span>
            <span className="hv-text"><strong>See how AWID works</strong><span>3 minutes, with sound</span></span>
          </span>
        </button>
      )}
    </div>
  );
}
