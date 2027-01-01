import "./Checkbox.scss";

const Checkbox = ({ name, id, checked, onClick, onChange, className = "", title, label, disabled = false }) => {
  return (
    <input
      className={`fm-checkbox ${className}`}
      type="checkbox"
      name={name}
      id={id}
      checked={checked}
      onClick={onClick}
      onChange={onChange}
      title={title}
      aria-label={label ?? title}
      disabled={disabled}
    />
  );
};

export default Checkbox;
