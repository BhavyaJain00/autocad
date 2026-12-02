"use client";

import { useCallback, useEffect, useRef, useState } from "react";

/** Minimal Web Speech API types (not in every TypeScript DOM lib). */
interface SpeechResultList {
  length: number;
  [index: number]: { isFinal: boolean; 0: { transcript: string } };
}
interface SpeechRecognitionLike {
  lang: string;
  continuous: boolean;
  interimResults: boolean;
  onresult: ((e: { resultIndex: number; results: SpeechResultList }) => void) | null;
  onerror: ((e: { error: string }) => void) | null;
  onend: (() => void) | null;
  start(): void;
  stop(): void;
  abort(): void;
}
type SpeechCtor = new () => SpeechRecognitionLike;

function speechCtor(): SpeechCtor | null {
  if (typeof window === "undefined") return null;
  const w = window as unknown as { SpeechRecognition?: SpeechCtor; webkitSpeechRecognition?: SpeechCtor };
  return w.SpeechRecognition ?? w.webkitSpeechRecognition ?? null;
}

export type VoiceState = "idle" | "listening";

/**
 * Dictation into the message box. Inside AutoCAD the WPF panel uses Windows speech recognition; in the browser this
 * uses the Web Speech API when the browser has it.
 */
export function useVoice({
  lang,
  onText,
  onFinal,
  onError,
}: {
  lang: string;
  onText: (text: string) => void;
  onFinal: (text: string) => void;
  onError: (message: string) => void;
}) {
  const [state, setState] = useState<VoiceState>("idle");
  const recognition = useRef<SpeechRecognitionLike | null>(null);
  const callbacks = useRef({ onText, onFinal, onError });
  useEffect(() => {
    callbacks.current = { onText, onFinal, onError };
  });

  useEffect(() => () => recognition.current?.abort(), []);

  const stop = useCallback(() => recognition.current?.stop(), []);

  const start = useCallback(() => {
    const Ctor = speechCtor();
    if (!Ctor) {
      callbacks.current.onError("Voice input isn't available in this browser. Inside AutoCAD it uses Windows speech recognition.");
      return;
    }
    const rec = new Ctor();
    rec.lang = lang;
    rec.continuous = false;
    rec.interimResults = true;
    let finalText = "";
    rec.onresult = (e) => {
      let interim = "";
      for (let i = e.resultIndex; i < e.results.length; i++) {
        const result = e.results[i];
        if (result.isFinal) finalText += result[0].transcript;
        else interim += result[0].transcript;
      }
      callbacks.current.onText((finalText + interim).trim());
    };
    rec.onerror = (e) => {
      const message =
        e.error === "not-allowed" || e.error === "service-not-allowed"
          ? "The microphone is blocked. Allow it for this page and try again."
          : e.error === "no-speech"
            ? "Nothing was heard. Try again a little closer to the microphone."
            : e.error === "audio-capture"
              ? "No microphone was found."
              : `Voice input stopped (${e.error}).`;
      if (e.error !== "aborted") callbacks.current.onError(message);
    };
    rec.onend = () => {
      setState("idle");
      recognition.current = null;
      if (finalText.trim()) callbacks.current.onFinal(finalText.trim());
    };
    recognition.current = rec;
    setState("listening");
    rec.start();
  }, [lang]);

  const toggle = useCallback(() => (state === "listening" ? stop() : start()), [state, start, stop]);

  return { state, toggle, stop };
}
