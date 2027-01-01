import { useEffect, useRef, useState } from "react";

export const useDetectOutsideClick = (handleOutsideClick = () => {}) => {
  const [isClicked, setIsClicked] = useState(false);
  const ref = useRef(null);
  // The listeners are added once; they call whatever handler the latest render passed
  const handler = useRef(handleOutsideClick);
  useEffect(() => {
    handler.current = handleOutsideClick;
  });

  useEffect(() => {
    const handleClick = (event) => {
      if (!ref.current?.contains(event.target)) {
        setIsClicked(true);
        handler.current(event, ref);
      } else {
        setIsClicked(false);
      }
    };
    document.addEventListener("click", handleClick, true);
    document.addEventListener("mousedown", handleClick, true);
    return () => {
      document.removeEventListener("click", handleClick, true);
      document.removeEventListener("mousedown", handleClick, true);
    };
  }, []);

  return { ref, isClicked, setIsClicked };
};
