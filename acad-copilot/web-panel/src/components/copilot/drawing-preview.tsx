/** Stand-in for the capture_view picture: a small plan drawn like AutoCAD model space (white lines on dark). */
export function DrawingPreview() {
  return (
    <svg
      viewBox="0 0 300 400"
      role="img"
      aria-label="Picture of the drawing"
      className="h-auto w-full rounded border border-line bg-[#212830]"
    >
      <g fill="none" stroke="#e8edf3" strokeWidth="3">
        <rect x="30" y="30" width="240" height="320" />
        <rect x="37" y="37" width="226" height="306" strokeWidth="1.5" />
      </g>
      <g stroke="#e8edf3" strokeWidth="2">
        <line x1="126" y1="37" x2="126" y2="190" />
        <line x1="37" y1="190" x2="263" y2="190" />
        <line x1="190" y1="190" x2="190" y2="343" />
        <line x1="190" y1="270" x2="263" y2="270" />
        <line x1="126" y1="110" x2="263" y2="110" />
      </g>
      {/* door swings */}
      <g fill="none" stroke="#62c980" strokeWidth="1.5">
        <path d="M126 150 A24 24 0 0 1 150 174" />
        <path d="M190 230 A20 20 0 0 0 210 250" />
        <path d="M90 190 A22 22 0 0 0 112 212" />
      </g>
      {/* windows */}
      <g stroke="#7ab9ff" strokeWidth="2">
        <line x1="263" y1="60" x2="263" y2="95" />
        <line x1="263" y1="130" x2="263" y2="170" />
        <line x1="60" y1="343" x2="110" y2="343" />
        <line x1="30" y1="230" x2="30" y2="280" />
      </g>
      {/* stair */}
      <g stroke="#a2acba" strokeWidth="1">
        {Array.from({ length: 8 }, (_, i) => (
          <line key={i} x1="200" x2="256" y1={282 + i * 7} y2={282 + i * 7} />
        ))}
      </g>
      <g fill="#f2ba55" fontFamily="Segoe UI, sans-serif" fontSize="11" textAnchor="middle">
        <text x="82" y="112">LIVING</text>
        <text x="195" y="75">KITCHEN</text>
        <text x="195" y="150">BED 1</text>
        <text x="110" y="270">PARKING</text>
        <text x="227" y="232">TOILET</text>
      </g>
      <g fill="#a2acba" fontFamily="Segoe UI, sans-serif" fontSize="9" textAnchor="middle">
        <text x="82" y="125">12&apos;X15&apos;</text>
        <text x="195" y="88">9&apos;X10&apos;</text>
        <text x="195" y="163">11&apos;X12&apos;</text>
      </g>
    </svg>
  );
}
