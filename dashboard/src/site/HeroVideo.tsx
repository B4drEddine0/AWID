import { useRef, useState } from "react";
import videoEn from "./media/awid-showcase.mp4";
import posterEn from "./media/awid-showcase-poster.webp";
import videoAr from "./media/awid-showcase-darija.mp4";
import posterAr from "./media/awid-showcase-darija-poster.webp";

// The hero's film: what Tunnel and Deploy do, narrated in English or in Moroccan Darija (the visitor picks; a browser set to
// Arabic starts on Darija). Nothing of it is downloaded until the visitor presses play (preload="none": only the poster loads
// with the page), and it never starts by itself, because it has narration. Its captions are part of the picture.
// Until it starts, one button covers the poster; after that the browser's own controls take over. Switching language after
// that loads the other film and plays it from the start.

type Lang = "en" | "ar";

const films: Record<Lang, {
  src: string; poster: string; label: string; htmlLang: string; dir: "ltr" | "rtl";
  title: string; detail: string; play: string; aria: string;
}> = {
  en: {
    src: videoEn, poster: posterEn, label: "English", htmlLang: "en", dir: "ltr",
    title: "See how AWID works", detail: "3 minutes, with sound",
    play: "Play the AWID video, 3 minutes, with sound",
    aria: "AWID in three minutes: sharing a local app with Tunnel, then running it with Deploy",
  },
  ar: {
    src: videoAr, poster: posterAr, label: "الدارجة", htmlLang: "ar-MA", dir: "rtl",
    title: "شوف كيفاش خدام AWID", detail: "4 دقايق، بالصوت",
    play: "Play the AWID video in Moroccan Darija, 4 minutes, with sound",
    aria: "AWID in Moroccan Darija, four minutes: sharing a local app with Tunnel, then running it with Deploy",
  },
};

function preferredLang(): Lang {
  const langs = typeof navigator === "undefined" ? [] : (navigator.languages ?? [navigator.language]);
  return langs[0]?.toLowerCase().startsWith("ar") ? "ar" : "en";
}

export function HeroVideo() {
  const ref = useRef<HTMLVideoElement>(null);
  const [started, setStarted] = useState(false);
  const [lang, setLang] = useState<Lang>(preferredLang);
  const film = films[lang];

  const play = () => {
    // Refused playback (a browser setting) leaves the visitor with the browser's controls, which work.
    ref.current?.play()?.catch(() => undefined);
  };

  const start = () => {
    setStarted(true);
    ref.current?.focus();   // the button is about to go: keep the keyboard on the player
    play();
  };

  const choose = (next: Lang) => {
    if (next === lang) return;
    setLang(next);
    if (!started) return;
    // React swaps src on the next render; load and play once it has.
    requestAnimationFrame(() => { ref.current?.load(); play(); });
  };

  return (
    <div className="hv-wrap">
      <div className="hv">
        <video
          ref={ref}
          className="hv-video"
          src={film.src}
          poster={film.poster}
          width={1920}
          height={1080}
          preload="none"
          playsInline
          controls={started}
          tabIndex={started ? 0 : -1}
          aria-label={film.aria}
        />
        {!started && (
          <button type="button" className="hv-play" dir={film.dir} onClick={start} aria-label={film.play}>
            <span className="hv-bar">
              <span className="hv-disc"><svg viewBox="0 0 24 24" aria-hidden="true" focusable="false"><path d="M8 5.2v13.6L19 12z" fill="currentColor" /></svg></span>
              <span className="hv-text" lang={film.htmlLang}><strong>{film.title}</strong><span>{film.detail}</span></span>
            </span>
          </button>
        )}
      </div>
      <div className="hv-lang" role="group" aria-label="Video language">
        {(Object.keys(films) as Lang[]).map((key) => (
          <button
            key={key}
            type="button"
            className="hv-lang-option"
            aria-pressed={key === lang}
            lang={films[key].htmlLang}
            onClick={() => choose(key)}
          >
            {films[key].label}
          </button>
        ))}
      </div>
    </div>
  );
}
