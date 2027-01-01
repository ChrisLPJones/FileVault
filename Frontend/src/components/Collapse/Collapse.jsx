import { useCollapse } from "react-collapsed";

const Collapse = ({ open, children }) => {
  const { getCollapseProps } = useCollapse({
    isExpanded: open,
    duration: 500,
  });

  return (
    <>
      <div {...getCollapseProps()}>{children}</div>
    </>
  );
};

export default Collapse;
