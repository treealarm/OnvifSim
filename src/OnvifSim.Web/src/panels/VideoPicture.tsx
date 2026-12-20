import type { ReactNode } from 'react';

// The server's own Motion JPEG stream as a picture box, shared by camera and radar previews. Changing
// the source remounts the image so the browser cancels the old HTTP connection and opens the new one;
// unmounting the inspector closes the last subscription.
export function VideoPicture({
  src,
  width,
  height,
  alt,
  children,
}: {
  src: string;
  width: number;
  height: number;
  alt: string;
  children?: ReactNode;
}) {
  return (
    <div className="preview" style={{ aspectRatio: `${Math.max(width, 1)} / ${Math.max(height, 1)}` }}>
      <img key={src} src={src} alt={alt} />
      {children}
    </div>
  );
}
