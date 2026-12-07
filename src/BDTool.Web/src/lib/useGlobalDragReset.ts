import { useEffect } from 'react'

export function isFileDrag(dataTransfer: DataTransfer | null | undefined): boolean {
  if (!dataTransfer) return false
  if (Array.from(dataTransfer.types ?? []).includes('Files')) return true
  return (dataTransfer.files?.length ?? 0) > 0
}

export function useGlobalDragReset(reset: () => void) {
  useEffect(() => {
    function onDocDragLeave(event: DragEvent) {
      if (!event.relatedTarget || !(event.relatedTarget instanceof Node) || !document.documentElement.contains(event.relatedTarget)) {
        reset()
      }
    }
    function onKeyDown(event: KeyboardEvent) {
      if (event.key === 'Escape') reset()
    }
    window.addEventListener('drop', reset, true)
    window.addEventListener('dragend', reset, true)
    window.addEventListener('blur', reset)
    window.addEventListener('keydown', onKeyDown)
    document.addEventListener('dragleave', onDocDragLeave)
    return () => {
      window.removeEventListener('drop', reset, true)
      window.removeEventListener('dragend', reset, true)
      window.removeEventListener('blur', reset)
      window.removeEventListener('keydown', onKeyDown)
      document.removeEventListener('dragleave', onDocDragLeave)
    }
  }, [reset])
}
